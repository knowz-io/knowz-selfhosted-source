using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Knowz.Core.Configuration;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Endpoints;
using Knowz.SelfHosted.API.Middleware;
using Knowz.SelfHosted.API.Services;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Models;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 10 isolation hardening tests (R10-1) covering:
/// - B1-R10-C1: Self-hosted revoked-membership &amp; demoted-role auth bypass across UserManagementService,
///   AuthService, InternalMcpEndpoints, AuthenticationMiddleware, AccountEndpoints, SelfHostedSSOService,
///   AdminEndpoints, and VaultAccessService.
/// - B4-R10-H1: Suspended/inactive tenant (Tenant.IsActive == false) auth and core CRUD/read bypass.
/// - B4-R10-H2: Vault-restricted Admin and Tenant-Admin privilege escalation across PromptEndpoints,
///   InboxEndpoints/InboxService, AuditEndpoints, KnowledgeEndpoints (/re-enrich-all, CanMutateGlobalCatalogAsync),
///   TagEndpoints, and EntityEndpoints.
/// </summary>
public sealed class Round10SelfHostedAuthAndAdminIsolationTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceHeader = "X-Service-Key";
    private const string JwtIssuerValue = "knowz-r10-issuer";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r10_1_{Guid.NewGuid():N}");
    private readonly string _serviceMarker = $"sh_r10_svc_{Guid.NewGuid():N}";
    private readonly string _jwtMarker = $"synthetic-r10-jwt-marker-{Guid.NewGuid():N}";
    private readonly string _userPassPhrase = $"R10!Vault-{Guid.NewGuid():N}";
    private readonly string _nextPassPhrase = $"R10!Next-{Guid.NewGuid():N}";

    private readonly string _superAdminCred = $"ksh_r10_sa_{Guid.NewGuid():N}";
    private readonly string _tenantAAdminCred = $"ksh_r10_ta_adm_{Guid.NewGuid():N}";
    private readonly string _tenantARestrictedRwAdminCred = $"ksh_r10_ta_rw_radm_{Guid.NewGuid():N}";
    private readonly string _tenantARestrictedRoAdminCred = $"ksh_r10_ta_ro_radm_{Guid.NewGuid():N}";
    private readonly string _tenantARegularCred = $"ksh_r10_ta_usr_{Guid.NewGuid():N}";
    private readonly string _multiTenantHomeAdminCred = $"ksh_r10_mt_ha_{Guid.NewGuid():N}";
    private readonly string _singleTenantRemovableCred = $"ksh_r10_st_rem_{Guid.NewGuid():N}";
    private readonly string _demotableAdminCred = $"ksh_r10_dem_adm_{Guid.NewGuid():N}";
    private readonly string _inactiveTenantAdminCred = $"ksh_r10_in_adm_{Guid.NewGuid():N}";
    private readonly string _inactiveTenantUserCred = $"ksh_r10_in_usr_{Guid.NewGuid():N}";
    private readonly string _revokedOnlyMembershipCred = $"ksh_r10_rev_only_{Guid.NewGuid():N}";

    private readonly Guid _tenantAId = Guid.NewGuid();
    private readonly Guid _tenantBId = Guid.NewGuid();
    private readonly Guid _inactiveTenantId = Guid.NewGuid();

    private readonly Guid _superAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantAAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantARestrictedRwAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantARestrictedRoAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantARegularUserId = Guid.NewGuid();
    private readonly Guid _multiTenantHomeAdminUserId = Guid.NewGuid();
    private readonly Guid _singleTenantRemovableUserId = Guid.NewGuid();
    private readonly Guid _demotableAdminUserId = Guid.NewGuid();
    private readonly Guid _inactiveTenantAdminUserId = Guid.NewGuid();
    private readonly Guid _inactiveTenantUserId = Guid.NewGuid();
    private readonly Guid _revokedOnlyMembershipUserId = Guid.NewGuid();

    private readonly Guid _vaultA1Id = Guid.NewGuid();
    private readonly Guid _vaultA2Id = Guid.NewGuid();
    private readonly Guid _vaultB1Id = Guid.NewGuid();
    private readonly Guid _inactiveVaultId = Guid.NewGuid();

    private readonly Guid _knowledgeA1Id = Guid.NewGuid();
    private readonly Guid _knowledgeA2Id = Guid.NewGuid();
    private readonly Guid _inactiveKnowledgeId = Guid.NewGuid();

    private readonly Guid _superAdminInboxId = Guid.NewGuid();
    private readonly Guid _regularUserInboxId = Guid.NewGuid();
    private readonly Guid _restrictedAdminInboxId = Guid.NewGuid();
    private readonly Guid _inactiveInboxId = Guid.NewGuid();

    private readonly Guid _tagAId = Guid.NewGuid();
    private readonly Guid _personAId = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly IEnrichmentOutboxWriter _enrichmentWriter = Substitute.For<IEnrichmentOutboxWriter>();

    public Round10SelfHostedAuthAndAdminIsolationTests()
    {
        Directory.CreateDirectory(_directory);
        var dbName = $"sh_r10_1_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var legacyCred = $"legacy_r10_{Guid.NewGuid():N}";

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", legacyCred);
            builder.UseSetting("SelfHosted:JwtSecret", _jwtMarker);
            builder.UseSetting("SelfHosted:JwtIssuer", JwtIssuerValue);
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", _directory);
            builder.UseSetting("MCP:ServiceKey", _serviceMarker);
            builder.UseSetting("Inbox:VisibilityScope", "PerUser");
            builder.UseSetting("SSO:Enabled", "true");
            builder.UseSetting("SSO:Google:ClientId", "r10-google-client");
            builder.UseSetting("SSO:Google:ClientSecret", $"cred-{Guid.NewGuid():N}");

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

                services.RemoveAll<IEnrichmentOutboxWriter>();
                services.AddSingleton(_enrichmentWriter);
            });
        });

        SeedFixture();
    }

    public void Dispose()
    {
        _factory.Dispose();
        SelfHostedSSOService.ClearOidcCache();
        SelfHostedSSOService.ClearStateStore();
        if (Directory.Exists(_directory))
        {
            try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        }
    }

    private SelfHostedDbContext CreateDb(Guid tenantId)
    {
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);
        return new SelfHostedDbContext(_dbOptions, tp);
    }

    private AuthService CreateAuthService(SelfHostedDbContext db) => new(
        db,
        Options.Create(new SelfHostedOptions
        {
            TenantId = _tenantAId,
            JwtSecret = _jwtMarker,
            JwtIssuer = JwtIssuerValue,
            JwtExpirationMinutes = 60
        }),
        NullLogger<AuthService>.Instance);

    private UserManagementService CreateUserMgmtService(SelfHostedDbContext db) => new(
        db,
        CreateAuthService(db),
        NullLogger<UserManagementService>.Instance);

    private void SeedFixture()
    {
        using var db = CreateDb(_tenantAId);

        db.Tenants.AddRange(
            new Tenant { Id = _tenantAId, Name = "Tenant A Active", Slug = "tenant-a", IsActive = true },
            new Tenant { Id = _tenantBId, Name = "Tenant B Active", Slug = "tenant-b", IsActive = true },
            new Tenant { Id = _inactiveTenantId, Name = "Tenant Suspended", Slug = "tenant-suspended", IsActive = false });

        var pwHash = BCrypt.Net.BCrypt.HashPassword(_userPassPhrase, workFactor: 4);

        db.Users.AddRange(
            new User { Id = _superAdminUserId, TenantId = _tenantAId, Username = "r10-superadmin", Email = "sa@r10.example", ApiKey = _superAdminCred, PasswordHash = pwHash, Role = UserRole.SuperAdmin, IsActive = true },
            new User { Id = _tenantAAdminUserId, TenantId = _tenantAId, Username = "r10-ta-admin", Email = "ta-adm@r10.example", ApiKey = _tenantAAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantARestrictedRwAdminUserId, TenantId = _tenantAId, Username = "r10-ta-rw-radm", Email = "ta-rw-radm@r10.example", ApiKey = _tenantARestrictedRwAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantARestrictedRoAdminUserId, TenantId = _tenantAId, Username = "r10-ta-ro-radm", Email = "ta-ro-radm@r10.example", ApiKey = _tenantARestrictedRoAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantARegularUserId, TenantId = _tenantAId, Username = "r10-ta-regular", Email = "ta-usr@r10.example", ApiKey = _tenantARegularCred, PasswordHash = pwHash, Role = UserRole.User, IsActive = true },
            new User { Id = _multiTenantHomeAdminUserId, TenantId = _tenantAId, Username = "r10-mt-home-admin", Email = "mt-ha@r10.example", ApiKey = _multiTenantHomeAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _singleTenantRemovableUserId, TenantId = _tenantAId, Username = "r10-st-removable", Email = "st-rem@r10.example", ApiKey = _singleTenantRemovableCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _demotableAdminUserId, TenantId = _tenantAId, Username = "r10-demotable-admin", Email = "dem-adm@r10.example", ApiKey = _demotableAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _inactiveTenantAdminUserId, TenantId = _inactiveTenantId, Username = "r10-inact-admin", Email = "in-adm@r10.example", ApiKey = _inactiveTenantAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _inactiveTenantUserId, TenantId = _inactiveTenantId, Username = "r10-inact-user", Email = "in-usr@r10.example", ApiKey = _inactiveTenantUserCred, PasswordHash = pwHash, Role = UserRole.User, IsActive = true },
            new User { Id = _revokedOnlyMembershipUserId, TenantId = _tenantAId, Username = "r10-revoked-only", Email = "rev-only@r10.example", ApiKey = _revokedOnlyMembershipCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true });

        db.UserTenantMemberships.AddRange(
            new UserTenantMembership { TenantId = _tenantAId, UserId = _superAdminUserId, Role = UserRole.SuperAdmin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantAAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARestrictedRwAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARestrictedRoAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARegularUserId, Role = UserRole.User, IsActive = true },
            // Multi-tenant home admin: Admin in Tenant A (home), User in Tenant B
            new UserTenantMembership { TenantId = _tenantAId, UserId = _multiTenantHomeAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantBId, UserId = _multiTenantHomeAdminUserId, Role = UserRole.User, IsActive = true },
            // Single-tenant removable Admin
            new UserTenantMembership { TenantId = _tenantAId, UserId = _singleTenantRemovableUserId, Role = UserRole.Admin, IsActive = true },
            // Demotable Admin in Tenant A
            new UserTenantMembership { TenantId = _tenantAId, UserId = _demotableAdminUserId, Role = UserRole.Admin, IsActive = true },
            // Suspended tenant members
            new UserTenantMembership { TenantId = _inactiveTenantId, UserId = _inactiveTenantAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _inactiveTenantId, UserId = _inactiveTenantUserId, Role = UserRole.User, IsActive = true },
            // User whose only membership is explicitly inactive
            new UserTenantMembership { TenantId = _tenantAId, UserId = _revokedOnlyMembershipUserId, Role = UserRole.Admin, IsActive = false });

        db.Vaults.AddRange(
            new Vault { Id = _vaultA1Id, TenantId = _tenantAId, Name = "Vault A1", IsDefault = true },
            new Vault { Id = _vaultA2Id, TenantId = _tenantAId, Name = "Vault A2" },
            new Vault { Id = _vaultB1Id, TenantId = _tenantBId, Name = "Vault B1", IsDefault = true },
            new Vault { Id = _inactiveVaultId, TenantId = _inactiveTenantId, Name = "Suspended Vault", IsDefault = true });

        db.UserPermissions.AddRange(
            new UserPermissions { TenantId = _tenantAId, UserId = _tenantAAdminUserId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { TenantId = _tenantAId, UserId = _tenantARestrictedRwAdminUserId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { TenantId = _tenantAId, UserId = _tenantARestrictedRoAdminUserId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { TenantId = _tenantAId, UserId = _tenantARegularUserId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { TenantId = _tenantAId, UserId = _revokedOnlyMembershipUserId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { TenantId = _inactiveTenantId, UserId = _inactiveTenantAdminUserId, HasAllVaultsAccess = true, CanCreateVaults = true });

        db.UserVaultAccess.AddRange(
            new UserVaultAccess { TenantId = _tenantAId, UserId = _tenantARestrictedRwAdminUserId, VaultId = _vaultA1Id, CanRead = true, CanWrite = true, CanDelete = true, CanManage = true },
            new UserVaultAccess { TenantId = _tenantAId, UserId = _tenantARestrictedRoAdminUserId, VaultId = _vaultA1Id, CanRead = true, CanWrite = false, CanDelete = false, CanManage = false },
            new UserVaultAccess { TenantId = _tenantAId, UserId = _tenantARegularUserId, VaultId = _vaultA1Id, CanRead = true, CanWrite = true, CanDelete = false, CanManage = false });

        db.KnowledgeItems.AddRange(
            new Knowledge { Id = _knowledgeA1Id, TenantId = _tenantAId, Title = "Item A1", Content = "Body A1", IsIndexed = false, BriefSummary = null, CreatedByUserId = _tenantAAdminUserId },
            new Knowledge { Id = _knowledgeA2Id, TenantId = _tenantAId, Title = "Item A2 Secret", Content = "Body A2 Secret", IsIndexed = false, BriefSummary = null, CreatedByUserId = _tenantAAdminUserId },
            new Knowledge { Id = _inactiveKnowledgeId, TenantId = _inactiveTenantId, Title = "Suspended Item", Content = "Suspended Body", IsIndexed = false, BriefSummary = null, CreatedByUserId = _inactiveTenantAdminUserId });

        db.KnowledgeVaults.AddRange(
            new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = _knowledgeA1Id, VaultId = _vaultA1Id, IsPrimary = true },
            new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = _knowledgeA2Id, VaultId = _vaultA2Id, IsPrimary = true },
            new KnowledgeVault { TenantId = _inactiveTenantId, KnowledgeId = _inactiveKnowledgeId, VaultId = _inactiveVaultId, IsPrimary = true });

        db.InboxItems.AddRange(
            new InboxItem { Id = _superAdminInboxId, TenantId = _tenantAId, Body = "SUPERADMIN_PRIVATE_INBOX_NOTE", CreatedByUserId = _superAdminUserId },
            new InboxItem { Id = _regularUserInboxId, TenantId = _tenantAId, Body = "REGULAR_USER_PRIVATE_INBOX_NOTE", CreatedByUserId = _tenantARegularUserId },
            new InboxItem { Id = _restrictedAdminInboxId, TenantId = _tenantAId, Body = "RESTRICTED_ADMIN_OWN_INBOX_NOTE", CreatedByUserId = _tenantARestrictedRwAdminUserId },
            new InboxItem { Id = _inactiveInboxId, TenantId = _inactiveTenantId, Body = "SUSPENDED_TENANT_INBOX_NOTE", CreatedByUserId = _inactiveTenantUserId });

        db.Tags.Add(new Tag { Id = _tagAId, TenantId = _tenantAId, Name = "global-tag-a" });
        db.Persons.Add(new Person { Id = _personAId, TenantId = _tenantAId, Name = "Global Person A" });

        db.PromptTemplates.Add(new PromptTemplate
        {
            Id = Guid.NewGuid(),
            TenantId = null,
            UserId = null,
            PromptKey = PromptKeys.SummarizePrompt,
            Scope = PromptScope.Platform,
            TemplateText = "Default platform summary prompt",
            IsSystemSeeded = true,
            UpdatedAt = DateTime.UtcNow
        });

        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantAId,
            EntityType = "Knowledge",
            EntityId = _knowledgeA2Id,
            Action = "Updated",
            UserId = _tenantAAdminUserId,
            UserEmail = "ta-adm@r10.example",
            Details = "SENSITIVE_VAULT_A2_AUDIT_ENTRY",
            Timestamp = DateTime.UtcNow
        });

        db.SaveChanges();
    }

    private HttpClient CreateApiKeyClient(string cred, Guid? sandboxVaultId = null, Guid? overrideTenantId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", cred);
        if (overrideTenantId.HasValue)
            client.DefaultRequestHeaders.Add("X-Tenant-Id", overrideTenantId.Value.ToString("D"));
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(ServiceHeader, _serviceMarker);
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        }
        return client;
    }

    private HttpClient CreateJwtClient(string jwt, Guid? sandboxVaultId = null, Guid? overrideTenantId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        if (overrideTenantId.HasValue)
            client.DefaultRequestHeaders.Add("X-Tenant-Id", overrideTenantId.Value.ToString("D"));
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(ServiceHeader, _serviceMarker);
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        }
        return client;
    }

    private string MintJwt(Guid userId, string name, Guid tenantId, UserRole role)
    {
        return Knowz.SelfHosted.Application.Extensions.JwtTokenHelper.GenerateToken(
            userId, name, tenantId, role, DateTime.UtcNow.AddMinutes(30),
            _jwtMarker, JwtIssuerValue, NullLogger.Instance);
    }

    // =========================================================================
    // B1-R10-C1: Revoked Membership & Demoted Role Auth Bypass
    // =========================================================================

    [Fact]
    public async Task B1_R10_C1_RemoveUserFromTenant_RehomesToRemainingLowestPrivilege_AndBlocksOldTenantEverywhere()
    {
        // Mint a valid Tenant A Admin JWT BEFORE removal
        var staleAdminJwtInA = MintJwt(_multiTenantHomeAdminUserId, "mt-ha", _tenantAId, UserRole.Admin);

        using (var db = CreateDb(_tenantAId))
        {
            var userMgmt = CreateUserMgmtService(db);
            await userMgmt.RemoveUserFromTenantAsync(_multiTenantHomeAdminUserId, _tenantAId);

            // Users.TenantId and Users.Role MUST be re-homed to Tenant B + User (NOT stale Tenant A + Admin!)
            var reloaded = await db.Users.AsNoTracking().SingleAsync(u => u.Id == _multiTenantHomeAdminUserId);
            Assert.Equal(_tenantBId, reloaded.TenantId);
            Assert.Equal(UserRole.User, reloaded.Role);
            Assert.True(reloaded.IsActive);

            // AuthService login / multi-tenant login / validate API key / switch tenant MUST strictly bind to Tenant B + User
            var auth = CreateAuthService(db);
            var loginRes = await auth.LoginAsync("r10-mt-home-admin", _userPassPhrase);
            Assert.Equal(_tenantBId, loginRes.User.TenantId);
            Assert.Equal(UserRole.User, loginRes.User.Role);
            var parsedLogin = new JwtSecurityTokenHandler().ReadJwtToken(loginRes.Token);
            Assert.Equal(_tenantBId.ToString(), parsedLogin.Claims.Single(c => c.Type == "tenantId").Value);
            Assert.Equal("User", parsedLogin.Claims.Single(c => c.Type == "role").Value);

            var mtRes = await auth.MultiTenantLoginAsync("r10-mt-home-admin", _userPassPhrase);
            Assert.False(mtRes.RequiresTenantSelection);
            Assert.Equal(_tenantBId, mtRes.User!.TenantId);
            Assert.Equal(UserRole.User, mtRes.User.Role);

            var apiRes = await auth.ValidateApiKeyAsync(_multiTenantHomeAdminCred);
            Assert.NotNull(apiRes);
            Assert.Equal(_tenantBId, apiRes!.User.TenantId);
            Assert.Equal(UserRole.User, apiRes.User.Role);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.SwitchTenantAsync(_multiTenantHomeAdminUserId, _tenantAId));
        }

        // Stale Tenant A Admin JWT MUST be rejected (403) on protected endpoints
        using var staleJwtClient = CreateJwtClient(staleAdminJwtInA);
        Assert.Equal(HttpStatusCode.Forbidden, (await staleJwtClient.GetAsync("/api/v1/knowledge")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staleJwtClient.GetAsync("/api/v1/admin/users")).StatusCode);

        // API key + X-Tenant-Id pointing to removed Tenant A MUST be rejected (403) — NEVER fall back!
        using var apiOverrideOldTenant = CreateApiKeyClient(_multiTenantHomeAdminCred, overrideTenantId: _tenantAId);
        Assert.Equal(HttpStatusCode.Forbidden, (await apiOverrideOldTenant.GetAsync("/api/v1/knowledge")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await apiOverrideOldTenant.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [Fact]
    public async Task B1_R10_C1_RemoveLastTenantMembership_DeactivatesUserRevokesApiKey_AndBlocksAllAuthPaths()
    {
        var staleAdminJwt = MintJwt(_singleTenantRemovableUserId, "st-rem", _tenantAId, UserRole.Admin);

        using (var db = CreateDb(_tenantAId))
        {
            var userMgmt = CreateUserMgmtService(db);
            await userMgmt.RemoveUserFromTenantAsync(_singleTenantRemovableUserId, _tenantAId);

            var reloaded = await db.Users.AsNoTracking().SingleAsync(u => u.Id == _singleTenantRemovableUserId);
            Assert.Equal(UserRole.User, reloaded.Role);
            Assert.False(reloaded.IsActive);
            Assert.Null(reloaded.ApiKey);

            var auth = CreateAuthService(db);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.LoginAsync("r10-st-removable", _userPassPhrase));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.MultiTenantLoginAsync("r10-st-removable", _userPassPhrase));
            Assert.Null(await auth.ValidateApiKeyAsync(_singleTenantRemovableCred));
        }

        // Stale JWT and old API key MUST be rejected (401/403)
        using var jwtClient = CreateJwtClient(staleAdminJwt);
        var jwtResp = await jwtClient.GetAsync("/api/v1/knowledge");
        Assert.True(jwtResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 for removed user JWT, got {jwtResp.StatusCode}");

        using var apiClient = CreateApiKeyClient(_singleTenantRemovableCred);
        var apiResp = await apiClient.GetAsync("/api/v1/knowledge");
        Assert.True(apiResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 for removed user API key, got {apiResp.StatusCode}");
    }

    [Fact]
    public async Task B1_R10_C1_UpdateUserTenantRole_DemotionSyncsUserRole_RejectsStaleAdminJwt_AndDowngradesAllIssuers()
    {
        var staleAdminJwt = MintJwt(_demotableAdminUserId, "dem-adm", _tenantAId, UserRole.Admin);

        using (var db = CreateDb(_tenantAId))
        {
            var userMgmt = CreateUserMgmtService(db);
            await userMgmt.UpdateUserTenantRoleAsync(_demotableAdminUserId, _tenantAId, UserRole.User);

            // Users.Role MUST be synchronized to User!
            var reloaded = await db.Users.AsNoTracking().SingleAsync(u => u.Id == _demotableAdminUserId);
            Assert.Equal(UserRole.User, reloaded.Role);

            // Fresh login / API key validation MUST mint role=User
            var auth = CreateAuthService(db);
            var loginRes = await auth.LoginAsync("r10-demotable-admin", _userPassPhrase);
            Assert.Equal(UserRole.User, loginRes.User.Role);
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(loginRes.Token);
            Assert.Equal("User", jwt.Claims.Single(c => c.Type == "role").Value);

            var apiRes = await auth.ValidateApiKeyAsync(_demotableAdminCred);
            Assert.NotNull(apiRes);
            Assert.Equal(UserRole.User, apiRes!.User.Role);
        }

        // Stale Admin JWT (jwtRole=Admin > liveRole=User) MUST be rejected by AuthenticationMiddleware!
        using var staleJwtClient = CreateJwtClient(staleAdminJwt);
        Assert.Equal(HttpStatusCode.Forbidden, (await staleJwtClient.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staleJwtClient.GetAsync("/api/v1/knowledge")).StatusCode);

        // API key MUST immediately observe live demoted role (403 on admin endpoints)
        using var apiClient = CreateApiKeyClient(_demotableAdminCred);
        Assert.Equal(HttpStatusCode.Forbidden, (await apiClient.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [Fact]
    public async Task B1_R10_C1_AccountChangePassword_PreservesActiveTenantAndLiveRole_NeverReissuesStaleAdminJwt()
    {
        // Multi-tenant user is Admin in Tenant A (home) and User in Tenant B.
        // While authenticated in Tenant B (User), changing password MUST return a JWT for Tenant B + User,
        // NOT jump to home Tenant A + Admin!
        var tenantBUserJwt = MintJwt(_multiTenantHomeAdminUserId, "mt-ha", _tenantBId, UserRole.User);
        using var client = CreateJwtClient(tenantBUserJwt);

        var resp = await client.PostAsJsonAsync("/api/v1/account/change-password", new
        {
            currentPassword = _userPassPhrase,
            newPassword = _nextPassPhrase
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var refreshedToken = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(refreshedToken));

        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(refreshedToken);
        Assert.Equal(_tenantBId.ToString(), parsed.Claims.Single(c => c.Type == "tenantId").Value);
        Assert.Equal("User", parsed.Claims.Single(c => c.Type == "role").Value);
    }

    [Fact]
    public async Task B1_R10_C1_InternalMcpAuthenticateAndSsoResolve_FailClosedWithNoApiKeyWhenNoActiveMembership()
    {
        using var mcpClient = _factory.CreateClient();
        mcpClient.DefaultRequestHeaders.Add(ServiceHeader, _serviceMarker);

        // 1. User whose only membership is inactive (IsActive=false) -> MUST fail closed and NOT leak apiKey
        var revokedAuthResp = await mcpClient.PostAsJsonAsync("/api/v1/internal/mcp/authenticate", new
        {
            username = "r10-revoked-only",
            password = _userPassPhrase
        });
        Assert.True(revokedAuthResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 for revoked membership MCP auth, got {revokedAuthResp.StatusCode}");
        var revokedBody = await revokedAuthResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_revokedOnlyMembershipCred, revokedBody, StringComparison.Ordinal);

        // 2. User in suspended tenant (Tenant.IsActive=false) -> MUST fail closed and NOT leak apiKey
        var suspendedAuthResp = await mcpClient.PostAsJsonAsync("/api/v1/internal/mcp/authenticate", new
        {
            username = "r10-inact-admin",
            password = _userPassPhrase
        });
        Assert.True(suspendedAuthResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 for suspended tenant MCP auth, got {suspendedAuthResp.StatusCode}");
        var suspendedBody = await suspendedAuthResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_inactiveTenantAdminCred, suspendedBody, StringComparison.Ordinal);

        // 3. Internal /api/v1/internal/sso/resolve for revoked-only membership user -> MUST fail closed (403) and NOT leak apiKey
        var ssoResolveRevoked = await mcpClient.PostAsJsonAsync("/api/v1/internal/sso/resolve", new
        {
            email = "rev-only@r10.example",
            provider = "Google",
            emailVerified = true
        });
        Assert.Equal(HttpStatusCode.Forbidden, ssoResolveRevoked.StatusCode);
        var ssoRevokedBody = await ssoResolveRevoked.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_revokedOnlyMembershipCred, ssoRevokedBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task B1_R10_C1_ApiKeyXTenantIdOverride_FailsClosedOnUnauthorizedRevokedOrInactiveTenant_NeverFallsBack()
    {
        // Regular user in Tenant A sending X-Tenant-Id for Tenant B (no membership) -> MUST 403, NEVER silently fall back to Tenant A!
        using var foreignOverride = CreateApiKeyClient(_tenantARegularCred, overrideTenantId: _tenantBId);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignOverride.GetAsync("/api/v1/knowledge")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreignOverride.GetAsync("/api/v1/vaults")).StatusCode);

        // Regular user sending X-Tenant-Id for suspended tenant -> MUST 403
        using var suspendedOverride = CreateApiKeyClient(_tenantARegularCred, overrideTenantId: _inactiveTenantId);
        Assert.Equal(HttpStatusCode.Forbidden, (await suspendedOverride.GetAsync("/api/v1/knowledge")).StatusCode);

        // User with revoked-only membership in Tenant A -> MUST 403 even without X-Tenant-Id
        using var revokedClient = CreateApiKeyClient(_revokedOnlyMembershipCred);
        Assert.Equal(HttpStatusCode.Forbidden, (await revokedClient.GetAsync("/api/v1/knowledge")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await revokedClient.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [Fact]
    public async Task B1_R10_C1_VaultAccessService_RejectsRevokedMembershipAndInactiveTenant_EvenWithStaleUsersRoleOrPermissions()
    {
        using (var dbA = CreateDb(_tenantAId))
        {
            var svcA = new VaultAccessService(dbA);
            // _revokedOnlyMembershipUserId has Users.Role=Admin, Users.TenantId=TenantA, UserPermissions.HasAllVaultsAccess=true,
            // BUT UserTenantMembership.IsActive=false! MUST fail closed across all methods!
            Assert.False(await svcA.HasAllVaultsAccessAsync(_revokedOnlyMembershipUserId));
            Assert.False(await svcA.HasVaultAccessAsync(_revokedOnlyMembershipUserId, _vaultA1Id));
            Assert.False(await svcA.CanCreateVaultsAsync(_revokedOnlyMembershipUserId));
            Assert.Empty(await svcA.GetAccessibleVaultIdsAsync(_revokedOnlyMembershipUserId, _tenantAId));
        }

        using (var dbInactive = CreateDb(_inactiveTenantId))
        {
            var svcInactive = new VaultAccessService(dbInactive);
            // Active membership & UserPermissions=true, BUT Tenant.IsActive == false! MUST fail closed!
            Assert.False(await svcInactive.HasAllVaultsAccessAsync(_inactiveTenantAdminUserId));
            Assert.False(await svcInactive.HasVaultAccessAsync(_inactiveTenantAdminUserId, _inactiveVaultId));
            Assert.False(await svcInactive.CanCreateVaultsAsync(_inactiveTenantAdminUserId));
            Assert.Empty(await svcInactive.GetAccessibleVaultIdsAsync(_inactiveTenantAdminUserId, _inactiveTenantId));
        }
    }

    [Fact]
    public async Task B1_R10_C1_SelfHostedSSOService_RejectsRevokedMembership_AndMintsLiveMembershipRole()
    {
        using var db = CreateDb(_tenantAId);

        var corpEntraTid = Guid.NewGuid().ToString("D");

        // Seed a user whose Users.Role is stale Admin, while live active membership is ONLY Tenant B + User!
        var staleSsoUserId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = staleSsoUserId,
            TenantId = _tenantAId,
            Username = "stale-sso-user",
            Email = "stale-sso@r10.example",
            PasswordHash = "SSO_ONLY_NO_PASSWORD",
            Role = UserRole.Admin, // stale!
            IsActive = true,
            OAuthProvider = "Microsoft",
            OAuthSubjectId = "sub-stale",
            OAuthEmail = "stale-sso@r10.example"
        });
        db.UserTenantMemberships.AddRange(
            new UserTenantMembership { TenantId = _tenantAId, UserId = staleSsoUserId, Role = UserRole.Admin, IsActive = false },
            new UserTenantMembership { TenantId = _tenantBId, UserId = staleSsoUserId, Role = UserRole.User, IsActive = true });

        // Bind revoked-only user to Microsoft subject as well
        var revokedUser = await db.Users.SingleAsync(u => u.Id == _revokedOnlyMembershipUserId);
        revokedUser.OAuthProvider = "Microsoft";
        revokedUser.OAuthSubjectId = "sub-revoked";
        await db.SaveChangesAsync();

        var ssoSvc = new SelfHostedSSOService(
            db,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SSO:Enabled"] = "true",
                ["SSO:AutoProvisionUsers"] = "false",
                ["SSO:Microsoft:ClientId"] = "r10-ms-client",
                ["SSO:Microsoft:ClientSecret"] = $"cred-{Guid.NewGuid():N}",
                ["SSO:Microsoft:DirectoryTenantId"] = corpEntraTid,
            }).Build(),
            Substitute.For<IHttpClientFactory>(),
            NullLogger<SelfHostedSSOService>.Instance,
            Options.Create(new SelfHostedOptions
            {
                TenantId = _tenantAId,
                JwtSecret = _jwtMarker,
                JwtIssuer = JwtIssuerValue,
                JwtExpirationMinutes = 60
            }));

        // 1. Revoked-only membership user MUST be rejected by FindOrCreateUserAsync
        var (revokedResolved, _) = await ssoSvc.FindOrCreateUserAsync(new ValidatedTokenClaims
        {
            SubjectId = "sub-revoked",
            Email = "rev-only@r10.example",
            TenantId = corpEntraTid,
            EmailVerified = true
        }, "Microsoft");
        Assert.Null(revokedResolved);

        // 2. Stale SSO user (Tenant A inactive Admin membership, Tenant B active User membership) ->
        // Full HandleCallbackAsync MUST mint JWT strictly for Tenant B + User (NOT stale Tenant A + Admin)!
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa) { KeyId = "r10-kid" };
        var nonce = "r10-nonce";
        var msAuthority = $"https://login.microsoftonline.com/{corpEntraTid}/v2.0";
        var idToken = MintMicrosoftIdToken(signingKey, msAuthority, "r10-ms-client", nonce, "sub-stale", "stale-sso@r10.example", corpEntraTid);
        var httpFactory = CreateMockOidcFactory(msAuthority, signingKey, idToken);

        SelfHostedSSOService.ClearOidcCache();
        SelfHostedSSOService.ClearStateStore();
        var state = "r10-state-token";
        SelfHostedSSOService.StateStore[state] = (new SSOStateData
        {
            Provider = "Microsoft",
            RedirectUri = "https://selfhosted.example/callback",
            CodeVerifier = "verifier",
            Nonce = nonce,
            CreatedAt = DateTime.UtcNow
        }, DateTime.UtcNow.AddMinutes(5));

        var ssoWithOidc = new SelfHostedSSOService(
            db,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SSO:Enabled"] = "true",
                ["SSO:AutoProvisionUsers"] = "false",
                ["SSO:Microsoft:ClientId"] = "r10-ms-client",
                ["SSO:Microsoft:ClientSecret"] = $"cred-{Guid.NewGuid():N}",
                ["SSO:Microsoft:DirectoryTenantId"] = corpEntraTid,
            }).Build(),
            httpFactory,
            NullLogger<SelfHostedSSOService>.Instance,
            Options.Create(new SelfHostedOptions
            {
                TenantId = _tenantAId,
                JwtSecret = _jwtMarker,
                JwtIssuer = JwtIssuerValue,
                JwtExpirationMinutes = 60
            }));

        var cb = await ssoWithOidc.HandleCallbackAsync("auth-code", state);
        Assert.True(cb.Success, cb.ErrorMessage);
        var parsedJwt = new JwtSecurityTokenHandler().ReadJwtToken(cb.Token);
        Assert.Equal(_tenantBId.ToString(), parsedJwt.Claims.Single(c => c.Type == "tenantId").Value);
        Assert.Equal("User", parsedJwt.Claims.Single(c => c.Type == "role").Value);
    }

    // =========================================================================
    // B4-R10-H1: Suspended/Inactive Tenant Auth & Core Endpoints Bypass
    // =========================================================================

    [Fact]
    public async Task B4_R10_H1_InactiveTenant_RejectedAcrossAuthFlowsJwtAndApiKeyOnCoreEndpoints()
    {
        // 1. AuthService MUST reject login, multi-tenant login, API key validation, select-tenant, and switch-tenant for suspended tenant
        using (var db = CreateDb(_inactiveTenantId))
        {
            var auth = CreateAuthService(db);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.LoginAsync("r10-inact-admin", _userPassPhrase));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.MultiTenantLoginAsync("r10-inact-admin", _userPassPhrase));
            Assert.Null(await auth.ValidateApiKeyAsync(_inactiveTenantAdminCred));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => auth.SwitchTenantAsync(_inactiveTenantAdminUserId, _inactiveTenantId));
        }

        // 2. Both API-key AND previously minted JWT for a suspended tenant MUST be rejected (403) across ALL core CRUD/read endpoints!
        var suspendedJwt = MintJwt(_inactiveTenantAdminUserId, "in-adm", _inactiveTenantId, UserRole.Admin);

        foreach (var (label, client) in new (string, HttpClient)[]
        {
            ("ApiKey", CreateApiKeyClient(_inactiveTenantAdminCred)),
            ("Jwt", CreateJwtClient(suspendedJwt))
        })
        {
            using (client)
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/knowledge")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/knowledge/{_inactiveKnowledgeId}")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/knowledge", new { title = "X", content = "Y", vaultId = _inactiveVaultId.ToString() })).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/vaults")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/inbox?page=1&pageSize=20")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/tags")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/entities?type=person")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/topics")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/audit-logs")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/knowledge/{_inactiveKnowledgeId}/comments")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/knowledge/{_inactiveKnowledgeId}/versions")).StatusCode);
                var reEnrich = await client.PostAsync("/api/v1/knowledge/re-enrich-all", null);
                Assert.True(reEnrich.StatusCode == HttpStatusCode.Forbidden, $"{label}: expected 403 on re-enrich-all, got {reEnrich.StatusCode}");
            }
        }
    }

    [Fact]
    public async Task B4_R10_H1_InactiveTenant_CoreServicesDefenseInDepth_FailClosedOnDirectCalls()
    {
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(_inactiveTenantId);
        using var db = new SelfHostedDbContext(_dbOptions, tp);

        var vaultSvc = new VaultService(new SelfHostedRepository<Vault>(db), db, tp, NullLogger<VaultService>.Instance);
        Assert.Null(await vaultSvc.GetVaultAsync(_inactiveVaultId, CancellationToken.None));
        Assert.Empty((await vaultSvc.ListVaultsAsync(true, CancellationToken.None)).Vaults);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            vaultSvc.CreateVaultAsync("Blocked", null, null, null, CancellationToken.None));

        var knowledgeSvc = new KnowledgeService(
            new SelfHostedRepository<Knowledge>(db),
            new SelfHostedRepository<Tag>(db),
            db,
            Substitute.For<ISearchService>(),
            Substitute.For<IOpenAIService>(),
            new SelfHostedChunkingService(),
            tp,
            NullLogger<KnowledgeService>.Instance);
        Assert.Null(await knowledgeSvc.GetKnowledgeItemAsync(_inactiveKnowledgeId, CancellationToken.None));
        Assert.Empty((await knowledgeSvc.ListKnowledgeItemsAsync(1, 20, "createdAt", "desc", null, null, null, null, null, CancellationToken.None)).Items);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            knowledgeSvc.CreateKnowledgeAsync("Blocked body", "Blocked", "Note", null, [], null, CancellationToken.None));

        var inboxSvc = new InboxService(
            new SelfHostedRepository<InboxItem>(db),
            db,
            knowledgeSvc,
            tp,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Inbox:VisibilityScope"] = "PerUser" }).Build(),
            NullLogger<InboxService>.Instance);
        Assert.Null(await inboxSvc.GetInboxItemAsync(_inactiveInboxId, CancellationToken.None, _inactiveTenantUserId, isCallerAdmin: true));
        Assert.Empty((await inboxSvc.ListInboxItemsAsync(1, 20, null, null, _inactiveTenantUserId, isCallerAdmin: true, CancellationToken.None)).Items);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            inboxSvc.CreateInboxItemAsync("Blocked inbox", _inactiveTenantUserId, CancellationToken.None));
    }

    // =========================================================================
    // B4-R10-H2: Vault-Restricted Admin & Tenant-Admin Escalation in 5 Surfaces
    // =========================================================================

    [Fact]
    public async Task B4_R10_H2_PromptEndpoints_RejectSandboxedAndVaultRestrictedAdmins_EnforceActiveTenant()
    {
        await using var promptApp = await BuildPromptEndpointsHostAsync();

        HttpClient MakePromptClient(string cred, Guid? sandboxVaultId = null)
        {
            var c = promptApp.GetTestClient();
            c.DefaultRequestHeaders.Add("X-Api-Key", cred);
            if (sandboxVaultId.HasValue)
            {
                c.DefaultRequestHeaders.Add(ServiceHeader, _serviceMarker);
                c.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
            }
            return c;
        }

        // 1. MCP-sandboxed SuperAdmin MUST be rejected (403) on /platform/* and /tenant/*
        using var sandboxedSa = MakePromptClient(_superAdminCred, sandboxVaultId: _vaultA1Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSa.GetAsync("/api/v1/prompts/platform")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSa.PutAsJsonAsync($"/api/v1/prompts/platform/{PromptKeys.SummarizePrompt}", new { templateText = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSa.PostAsync($"/api/v1/prompts/platform/{PromptKeys.SummarizePrompt}/reset", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSa.GetAsync("/api/v1/prompts/tenant")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSa.PutAsJsonAsync($"/api/v1/prompts/tenant/{PromptKeys.SummarizePrompt}", new { templateText = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSa.DeleteAsync($"/api/v1/prompts/tenant/{PromptKeys.SummarizePrompt}")).StatusCode);

        // 2. Vault-restricted Admin MUST be rejected (403) on /tenant/*
        using var restrictedAdmin = MakePromptClient(_tenantARestrictedRwAdminCred);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.GetAsync("/api/v1/prompts/tenant")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.PutAsJsonAsync($"/api/v1/prompts/tenant/{PromptKeys.SummarizePrompt}", new { templateText = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.DeleteAsync($"/api/v1/prompts/tenant/{PromptKeys.SummarizePrompt}")).StatusCode);

        // 3. Inactive tenant Admin MUST be rejected (403) on /tenant/* and /user/*
        using var inactiveAdmin = MakePromptClient(_inactiveTenantAdminCred);
        Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.GetAsync("/api/v1/prompts/tenant")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.GetAsync("/api/v1/prompts/user")).StatusCode);

        // 4. Positive control: full unrestricted active Tenant Admin CAN manage /tenant/* prompts
        using var fullAdmin = MakePromptClient(_tenantAAdminCred);
        Assert.Equal(HttpStatusCode.OK, (await fullAdmin.GetAsync("/api/v1/prompts/tenant")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fullAdmin.PutAsJsonAsync($"/api/v1/prompts/tenant/{PromptKeys.SummarizePrompt}", new { templateText = "Tenant custom prompt" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await fullAdmin.DeleteAsync($"/api/v1/prompts/tenant/{PromptKeys.SummarizePrompt}")).StatusCode);
    }

    private async Task<WebApplication> BuildPromptEndpointsHostAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SelfHosted:JwtSecret"] = _jwtMarker,
            ["SelfHosted:JwtIssuer"] = JwtIssuerValue,
            ["MCP:ServiceKey"] = _serviceMarker
        });
        builder.Services.Configure<SelfHostedOptions>(opts =>
        {
            opts.TenantId = _tenantAId;
            opts.JwtSecret = _jwtMarker;
            opts.JwtIssuer = JwtIssuerValue;
            opts.JwtExpirationMinutes = 60;
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ITenantProvider, HttpTenantProvider>();
        builder.Services.AddScoped<IMcpSandboxContext, McpSandboxContext>();
        builder.Services.AddSingleton(_dbOptions);
        builder.Services.AddScoped(sp => new SelfHostedDbContext(
            sp.GetRequiredService<DbContextOptions<SelfHostedDbContext>>(),
            sp.GetRequiredService<ITenantProvider>()));
        builder.Services.AddScoped<IAuthService, AuthService>();
        builder.Services.AddScoped<IVaultAccessService, VaultAccessService>();
        builder.Services.AddSingleton<PromptResolutionService>();
        builder.Services.AddScoped<PromptManagementService>();

        var app = builder.Build();
        app.UseMiddleware<AuthenticationMiddleware>();
        app.UseMiddleware<McpSandboxMiddleware>();
        app.MapPromptEndpoints();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task B4_R10_H2_InboxPerUser_BlocksVaultRestrictedAdminCrossUser_AndProtectsSuperAdminPrivateItemsFromTenantAdmin()
    {
        // 1. Vault-restricted Admin MUST NOT read, update, delete, convert, or batch-convert other users' private PerUser inbox items!
        using var restrictedAdmin = CreateApiKeyClient(_tenantARestrictedRwAdminCred);
        var rListResp = await restrictedAdmin.GetAsync("/api/v1/inbox?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, rListResp.StatusCode);
        var rListRaw = await rListResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("REGULAR_USER_PRIVATE_INBOX_NOTE", rListRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("SUPERADMIN_PRIVATE_INBOX_NOTE", rListRaw, StringComparison.Ordinal);
        Assert.Contains("RESTRICTED_ADMIN_OWN_INBOX_NOTE", rListRaw, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await restrictedAdmin.GetAsync($"/api/v1/inbox/{_regularUserInboxId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await restrictedAdmin.PutAsJsonAsync($"/api/v1/inbox/{_regularUserInboxId}", new { body = "Tampered" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await restrictedAdmin.PostAsJsonAsync($"/api/v1/inbox/{_regularUserInboxId}/convert", new { vaultId = _vaultA1Id.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await restrictedAdmin.DeleteAsync($"/api/v1/inbox/{_regularUserInboxId}")).StatusCode);

        var rBatchResp = await restrictedAdmin.PostAsJsonAsync("/api/v1/inbox/batch-convert", new
        {
            ids = new[] { _regularUserInboxId, _superAdminInboxId },
            vaultId = _vaultA1Id.ToString()
        });
        Assert.Equal(HttpStatusCode.OK, rBatchResp.StatusCode);
        var rBatch = JsonSerializer.Deserialize<BatchConvertResult>(await rBatchResp.Content.ReadAsStringAsync(), WebJson)!;
        Assert.Equal(0, rBatch.Converted);
        Assert.Equal(2, rBatch.Failed);

        // 2. Full Tenant Admin (HasAllVaultsAccess=true, !SuperAdmin) MUST NOT read, update, convert, or delete a SuperAdmin's private PerUser inbox item!
        using var fullAdmin = CreateApiKeyClient(_tenantAAdminCred);
        var aListResp = await fullAdmin.GetAsync("/api/v1/inbox?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, aListResp.StatusCode);
        var aListRaw = await aListResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SUPERADMIN_PRIVATE_INBOX_NOTE", aListRaw, StringComparison.Ordinal);
        Assert.Contains("REGULAR_USER_PRIVATE_INBOX_NOTE", aListRaw, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await fullAdmin.GetAsync($"/api/v1/inbox/{_superAdminInboxId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fullAdmin.PutAsJsonAsync($"/api/v1/inbox/{_superAdminInboxId}", new { body = "Tampered by TA" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fullAdmin.PostAsJsonAsync($"/api/v1/inbox/{_superAdminInboxId}/convert", new { vaultId = _vaultA1Id.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fullAdmin.DeleteAsync($"/api/v1/inbox/{_superAdminInboxId}")).StatusCode);

        var aBatchResp = await fullAdmin.PostAsJsonAsync("/api/v1/inbox/batch-convert", new
        {
            ids = new[] { _superAdminInboxId },
            vaultId = _vaultA1Id.ToString()
        });
        Assert.Equal(HttpStatusCode.OK, aBatchResp.StatusCode);
        var aBatch = JsonSerializer.Deserialize<BatchConvertResult>(await aBatchResp.Content.ReadAsStringAsync(), WebJson)!;
        Assert.Equal(0, aBatch.Converted);
        Assert.Equal(1, aBatch.Failed);

        // 3. Positive control: SuperAdmin CAN still access own private inbox item
        using var superAdmin = CreateApiKeyClient(_superAdminCred);
        var saGet = await superAdmin.GetAsync($"/api/v1/inbox/{_superAdminInboxId}");
        Assert.Equal(HttpStatusCode.OK, saGet.StatusCode);
        Assert.Contains("SUPERADMIN_PRIVATE_INBOX_NOTE", await saGet.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task B4_R10_H2_AuditEndpoints_AndReEnrichAll_AndGlobalCatalog_RejectVaultRestrictedAdmin()
    {
        using var restrictedRwAdmin = CreateApiKeyClient(_tenantARestrictedRwAdminCred);
        using var restrictedRoAdmin = CreateApiKeyClient(_tenantARestrictedRoAdminCred);
        using var fullAdmin = CreateApiKeyClient(_tenantAAdminCred);

        // 1. AuditEndpoints: vault-restricted Admin MUST be rejected (403); full Admin allowed
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRwAdmin.GetAsync("/api/v1/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRoAdmin.GetAsync("/api/v1/audit-logs")).StatusCode);
        var okAudit = await fullAdmin.GetAsync("/api/v1/audit-logs");
        Assert.Equal(HttpStatusCode.OK, okAudit.StatusCode);

        // 2. POST /api/v1/knowledge/re-enrich-all: vault-restricted Admin MUST be rejected (403); full Admin allowed
        _enrichmentWriter.ClearReceivedCalls();
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRwAdmin.PostAsync("/api/v1/knowledge/re-enrich-all", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRoAdmin.PostAsync("/api/v1/knowledge/re-enrich-all", null)).StatusCode);
        await _enrichmentWriter.DidNotReceive().EnqueueAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        var okReEnrich = await fullAdmin.PostAsync("/api/v1/knowledge/re-enrich-all", null);
        Assert.Equal(HttpStatusCode.OK, okReEnrich.StatusCode);

        // 3. TagEndpoints & EntityEndpoints (CanMutateGlobalCatalogAsync):
        // Vault-restricted Admin (even with RW on Vault A1) MUST be rejected on PUT/DELETE global tags and entities!
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRwAdmin.PutAsJsonAsync($"/api/v1/tags/{_tagAId}", new { name = "hijacked-tag" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRwAdmin.DeleteAsync($"/api/v1/tags/{_tagAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRwAdmin.PutAsJsonAsync($"/api/v1/entities/{_personAId}", new { type = "person", name = "Hijacked Person" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRwAdmin.DeleteAsync($"/api/v1/entities/{_personAId}?type=person")).StatusCode);

        // Read-only vault-restricted Admin MUST ALSO be rejected on POST global tags and entities!
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRoAdmin.PostAsJsonAsync("/api/v1/tags", new { name = "ro-admin-tag" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restrictedRoAdmin.PostAsJsonAsync("/api/v1/entities", new { type = "person", name = "RO Admin Person" })).StatusCode);

        // Positive control: full unrestricted active Tenant Admin CAN update global tags and entities
        Assert.Equal(HttpStatusCode.OK, (await fullAdmin.PutAsJsonAsync($"/api/v1/tags/{_tagAId}", new { name = "renamed-by-full-admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fullAdmin.PutAsJsonAsync($"/api/v1/entities/{_personAId}", new { type = "person", name = "Renamed By Full Admin" })).StatusCode);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static string MintMicrosoftIdToken(
        RsaSecurityKey signingKey, string issuer, string clientId, string nonce, string sub, string email, string tid)
    {
        var claims = new[]
        {
            new Claim("nonce", nonce),
            new Claim("sub", sub),
            new Claim("email", email),
            new Claim("tid", tid),
            new Claim("xms_edov", "1")
        };
        var creds = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256);
        var jwt = new JwtSecurityToken(
            issuer: issuer,
            audience: clientId,
            claims: claims,
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private static IHttpClientFactory CreateMockOidcFactory(string authority, RsaSecurityKey signingKey, string idToken)
    {
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(signingKey);
        var jwksJson = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new { kty = jwk.Kty, use = "sig", kid = jwk.Kid, alg = SecurityAlgorithms.RsaSha256, n = jwk.N, e = jwk.E }
            }
        });
        var baseUrl = authority.TrimEnd('/');
        var discoveryUrl = baseUrl + "/.well-known/openid-configuration";
        var jwksUrl = baseUrl + "/jwks";
        var tokenUrl = baseUrl + "/token";
        var discoveryJson = JsonSerializer.Serialize(new
        {
            issuer = baseUrl,
            authorization_endpoint = baseUrl + "/authorize",
            token_endpoint = tokenUrl,
            jwks_uri = jwksUrl
        });
        var tokenJson = JsonSerializer.Serialize(new { id_token = idToken, access_token = "unused" });

        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new StubOidcHandler(discoveryUrl, discoveryJson, jwksUrl, jwksJson, tokenUrl, tokenJson)));
        factory.CreateClient().Returns(_ => new HttpClient(new StubOidcHandler(discoveryUrl, discoveryJson, jwksUrl, jwksJson, tokenUrl, tokenJson)));
        return factory;
    }

    private sealed class StubOidcHandler(
        string discoveryUrl, string discoveryJson, string jwksUrl, string jwksJson, string tokenUrl, string tokenJson)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString();
            if (url == discoveryUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(discoveryJson, Encoding.UTF8, "application/json") });
            if (url == jwksUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(jwksJson, Encoding.UTF8, "application/json") });
            if (url == tokenUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(tokenJson, Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class ContextFactory(DbContextOptions<SelfHostedDbContext> options, ITenantProvider tenantProvider)
        : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider);
    }
}
