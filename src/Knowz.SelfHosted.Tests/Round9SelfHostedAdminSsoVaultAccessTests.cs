using System.IdentityModel.Tokens.Jwt;
using System.Net;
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
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Models;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc.Testing;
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
/// Round 9 isolation hardening tests (R9-4A) covering:
/// - B4-R9-C1 / B1-R9-C1: Admin plaintext ApiKey disclosure, SuperAdmin hiding, multi-tenant credential/role protection, active tenant &amp; MCP sandbox
/// - B4-R9-C3 / B3-R9-C2: Self-hosted web SSO nOAuth / email verification, fail-open tid, inactive tenant, subject overwrite, internal SSO config allowedTenantIds
/// - B4-R9-H1 / B1-R9-H1: Vault-restricted Admin self-escalation, peer-Admin/SuperAdmin protection, composite (TenantId, UserId) UserPermissions multi-tenant vault-RBAC isolation
/// </summary>
public sealed class Round9SelfHostedAdminSsoVaultAccessTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceKeyHeader = "X-Service-Key";
    private const string MicrosoftConsumerTenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";
    private const string MicrosoftCommonAuthority = "https://login.microsoftonline.com/common/v2.0";
    private const string GoogleAuthority = "https://accounts.google.com";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r9_4a_{Guid.NewGuid():N}");
    private readonly string _serviceMarker = $"sh_r9_svc_{Guid.NewGuid():N}";
    private readonly string _jwtMarker = $"synthetic-r9-jwt-marker-{Guid.NewGuid():N}";

    private readonly string _initialUserCred = $"Init-{Guid.NewGuid():N}!A1";
    private readonly string _superAdminCred = $"ksh_r9_sa_{Guid.NewGuid():N}";
    private readonly string _tenantAAdminCred = $"ksh_r9_ta_adm_{Guid.NewGuid():N}";
    private readonly string _tenantAPeerAdminCred = $"ksh_r9_ta_padm_{Guid.NewGuid():N}";
    private readonly string _tenantARestrictedAdminCred = $"ksh_r9_ta_radm_{Guid.NewGuid():N}";
    private readonly string _tenantARegularCred = $"ksh_r9_ta_usr_{Guid.NewGuid():N}";
    private readonly string _multiTenantPrivCred = $"ksh_r9_mt_priv_{Guid.NewGuid():N}";
    private readonly string _multiTenantRegCred = $"ksh_r9_mt_reg_{Guid.NewGuid():N}";
    private readonly string _multiTenantUnsetCred = $"ksh_r9_mt_unset_{Guid.NewGuid():N}";
    private readonly string _tenantBAdminCred = $"ksh_r9_tb_adm_{Guid.NewGuid():N}";
    private readonly string _inactiveAdminCred = $"ksh_r9_in_adm_{Guid.NewGuid():N}";

    private readonly Guid _tenantAId = Guid.NewGuid();
    private readonly Guid _tenantBId = Guid.NewGuid();
    private readonly Guid _inactiveTenantId = Guid.NewGuid();

    private readonly Guid _superAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantAAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantAPeerAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantARestrictedAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantARegularUserId = Guid.NewGuid();
    private readonly Guid _multiTenantPrivUserId = Guid.NewGuid();
    private readonly Guid _multiTenantRegUserId = Guid.NewGuid();
    private readonly Guid _multiTenantUnsetUserId = Guid.NewGuid();
    private readonly Guid _tenantBAdminUserId = Guid.NewGuid();
    private readonly Guid _inactiveAdminUserId = Guid.NewGuid();
    private readonly Guid _inactiveRegularUserId = Guid.NewGuid();

    private readonly Guid _vaultA1Id = Guid.NewGuid();
    private readonly Guid _vaultA2Id = Guid.NewGuid();
    private readonly Guid _vaultB1Id = Guid.NewGuid();
    private readonly Guid _vaultB2Id = Guid.NewGuid();
    private readonly Guid _inactiveVaultId = Guid.NewGuid();

    private readonly string _corpEntraTid1 = Guid.NewGuid().ToString("D");
    private readonly string _corpEntraTid2 = Guid.NewGuid().ToString("D");

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;
    private readonly WebApplicationFactory<Program> _factory;

    public Round9SelfHostedAdminSsoVaultAccessTests()
    {
        Directory.CreateDirectory(_directory);
        var dbName = $"sh_r9_4a_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var legacyCred = $"legacy_r9_{Guid.NewGuid():N}";

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", legacyCred);
            builder.UseSetting("SelfHosted:JwtSecret", _jwtMarker);
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", _directory);
            builder.UseSetting("MCP:ServiceKey", _serviceMarker);
            builder.UseSetting("SSO:Enabled", "true");
            builder.UseSetting("SSO:Microsoft:ClientId", "r9-ms-client-id");
            builder.UseSetting("SSO:Microsoft:DirectoryTenantId", $"{_corpEntraTid1}, {_corpEntraTid2}");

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

    private void SeedFixture()
    {
        using var db = CreateDb(_tenantAId);

        db.Tenants.AddRange(
            new Tenant { Id = _tenantAId, Name = "Tenant A Default", Slug = "default", IsActive = true },
            new Tenant { Id = _tenantBId, Name = "Tenant B Secret Corp", Slug = "tenant-b-secret", IsActive = true },
            new Tenant { Id = _inactiveTenantId, Name = "Inactive Tenant", Slug = "inactive-tenant", IsActive = false });

        var pwHash = BCrypt.Net.BCrypt.HashPassword(_initialUserCred, workFactor: 4);

        db.Users.AddRange(
            new User { Id = _superAdminUserId, TenantId = _tenantAId, Username = "superadmin", Email = "superadmin@corp.example", ApiKey = _superAdminCred, PasswordHash = pwHash, Role = UserRole.SuperAdmin, IsActive = true },
            new User { Id = _tenantAAdminUserId, TenantId = _tenantAId, Username = "ta-admin", Email = "ta-admin@corp.example", ApiKey = _tenantAAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantAPeerAdminUserId, TenantId = _tenantAId, Username = "ta-peer-admin", Email = "ta-peer@corp.example", ApiKey = _tenantAPeerAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantARestrictedAdminUserId, TenantId = _tenantAId, Username = "ta-radmin", Email = "ta-radmin@corp.example", ApiKey = _tenantARestrictedAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantARegularUserId, TenantId = _tenantAId, Username = "ta-regular", Email = "ta-regular@corp.example", ApiKey = _tenantARegularCred, PasswordHash = pwHash, Role = UserRole.User, IsActive = true },
            new User { Id = _multiTenantPrivUserId, TenantId = _tenantAId, Username = "mt-priv", Email = "mt-priv@corp.example", ApiKey = _multiTenantPrivCred, PasswordHash = pwHash, Role = UserRole.User, IsActive = true },
            new User { Id = _multiTenantRegUserId, TenantId = _tenantAId, Username = "mt-reg", Email = "mt-reg@corp.example", ApiKey = _multiTenantRegCred, PasswordHash = pwHash, Role = UserRole.User, IsActive = true },
            new User { Id = _multiTenantUnsetUserId, TenantId = _tenantAId, Username = "mt-unset", Email = "mt-unset@corp.example", ApiKey = _multiTenantUnsetCred, PasswordHash = pwHash, Role = UserRole.User, IsActive = true },
            new User { Id = _tenantBAdminUserId, TenantId = _tenantBId, Username = "tb-admin", Email = "tb-admin@corp.example", ApiKey = _tenantBAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _inactiveAdminUserId, TenantId = _inactiveTenantId, Username = "in-admin", Email = "in-admin@corp.example", ApiKey = _inactiveAdminCred, PasswordHash = pwHash, Role = UserRole.Admin, IsActive = true },
            new User { Id = _inactiveRegularUserId, TenantId = _inactiveTenantId, Username = "in-user", Email = "in-user@corp.example", PasswordHash = pwHash, Role = UserRole.User, IsActive = true });

        db.UserTenantMemberships.AddRange(
            new UserTenantMembership { TenantId = _tenantAId, UserId = _superAdminUserId, Role = UserRole.SuperAdmin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantAAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantAPeerAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARestrictedAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARegularUserId, Role = UserRole.User, IsActive = true },
            // Multi-tenant user: User in Tenant A, Admin in Tenant B
            new UserTenantMembership { TenantId = _tenantAId, UserId = _multiTenantPrivUserId, Role = UserRole.User, IsActive = true },
            new UserTenantMembership { TenantId = _tenantBId, UserId = _multiTenantPrivUserId, Role = UserRole.Admin, IsActive = true },
            // Multi-tenant user: User in Tenant A, User in Tenant B
            new UserTenantMembership { TenantId = _tenantAId, UserId = _multiTenantRegUserId, Role = UserRole.User, IsActive = true },
            new UserTenantMembership { TenantId = _tenantBId, UserId = _multiTenantRegUserId, Role = UserRole.User, IsActive = true },
            // Multi-tenant user: HasAllVaultsAccess=true in Tenant A, NO UserPermissions row in Tenant B
            new UserTenantMembership { TenantId = _tenantAId, UserId = _multiTenantUnsetUserId, Role = UserRole.User, IsActive = true },
            new UserTenantMembership { TenantId = _tenantBId, UserId = _multiTenantUnsetUserId, Role = UserRole.User, IsActive = true },
            // Tenant B Admin
            new UserTenantMembership { TenantId = _tenantBId, UserId = _tenantBAdminUserId, Role = UserRole.Admin, IsActive = true },
            // Inactive tenant users
            new UserTenantMembership { TenantId = _inactiveTenantId, UserId = _inactiveAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _inactiveTenantId, UserId = _inactiveRegularUserId, Role = UserRole.User, IsActive = true });

        db.Vaults.AddRange(
            new Vault { Id = _vaultA1Id, TenantId = _tenantAId, Name = "Vault A1", IsDefault = true },
            new Vault { Id = _vaultA2Id, TenantId = _tenantAId, Name = "Vault A2" },
            new Vault { Id = _vaultB1Id, TenantId = _tenantBId, Name = "Vault B1", IsDefault = true },
            new Vault { Id = _vaultB2Id, TenantId = _tenantBId, Name = "Vault B2" },
            new Vault { Id = _inactiveVaultId, TenantId = _inactiveTenantId, Name = "Inactive Vault", IsDefault = true });

        db.UserPermissions.AddRange(
            new UserPermissions { TenantId = _tenantAId, UserId = _tenantAAdminUserId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { TenantId = _tenantAId, UserId = _tenantAPeerAdminUserId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { TenantId = _tenantAId, UserId = _tenantARestrictedAdminUserId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { TenantId = _tenantAId, UserId = _multiTenantRegUserId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { TenantId = _tenantAId, UserId = _multiTenantUnsetUserId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { TenantId = _tenantBId, UserId = _tenantBAdminUserId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { TenantId = _inactiveTenantId, UserId = _inactiveAdminUserId, HasAllVaultsAccess = true, CanCreateVaults = true });

        db.UserVaultAccess.AddRange(
            new UserVaultAccess { TenantId = _tenantAId, UserId = _tenantARestrictedAdminUserId, VaultId = _vaultA1Id, CanRead = true, CanWrite = true, CanDelete = true, CanManage = true },
            new UserVaultAccess { TenantId = _tenantAId, UserId = _multiTenantRegUserId, VaultId = _vaultA1Id, CanRead = true, CanWrite = false, CanDelete = false, CanManage = false });

        db.SaveChanges();
    }

    private HttpClient CreateClient(string cred, Guid? sandboxVaultId = null, Guid? overrideTenantId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", cred);
        if (overrideTenantId.HasValue)
            client.DefaultRequestHeaders.Add("X-Tenant-Id", overrideTenantId.Value.ToString("D"));
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceMarker);
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        }
        return client;
    }

    // =========================================================================
    // Finding 1 (B4-R9-C1 / B1-R9-C1): Admin Plaintext ApiKey Disclosure,
    // SuperAdmin Hiding, Multi-Tenant Credential/Role Protection, Active Tenant & Sandbox
    // =========================================================================

    [Fact]
    public async Task B4_R9_C1_AdminListAndGetUsers_NeverDisclosePlaintextApiKey_AndHideSuperAdminFromTenantAdmin()
    {
        using var adminA = CreateClient(_tenantAAdminCred);
        using var superAdmin = CreateClient(_superAdminCred);

        // 1. Tenant A Admin listing users MUST NOT see SuperAdmin or ANY plaintext ApiKey
        var listResp = await adminA.GetAsync("/api/v1/admin/users");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var listRaw = await listResp.Content.ReadAsStringAsync();

        Assert.DoesNotContain(_superAdminCred, listRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(_tenantAPeerAdminCred, listRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(_tenantARegularCred, listRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(_tenantAAdminCred, listRaw, StringComparison.Ordinal);

        var listUsers = JsonSerializer.Deserialize<List<UserDto>>(listRaw, WebJson)!;
        Assert.DoesNotContain(listUsers, u => u.Id == _superAdminUserId || u.Role == UserRole.SuperAdmin);
        Assert.All(listUsers, u => Assert.Null(u.ApiKey));
        var listedRegular = Assert.Single(listUsers, u => u.Id == _tenantARegularUserId);
        Assert.True(listedRegular.HasApiKey);
        Assert.NotNull(listedRegular.ApiKeyMask);
        Assert.StartsWith("ksh_****", listedRegular.ApiKeyMask);

        // 2. Tenant A Admin GET /users/{superAdminId} MUST NOT succeed or disclose SuperAdmin / ApiKey
        var getSaResp = await adminA.GetAsync($"/api/v1/admin/users/{_superAdminUserId}");
        Assert.True(getSaResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
            $"Expected 404/403 for Tenant Admin reading SuperAdmin, got {getSaResp.StatusCode}");
        var getSaRaw = await getSaResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_superAdminCred, getSaRaw, StringComparison.Ordinal);

        // 3. Tenant A Admin GET /users/{peerAdminId} and GET /users/{regularUserId} MUST NOT return plaintext ApiKey
        var getPeerResp = await adminA.GetAsync($"/api/v1/admin/users/{_tenantAPeerAdminUserId}");
        Assert.Equal(HttpStatusCode.OK, getPeerResp.StatusCode);
        var getPeerRaw = await getPeerResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_tenantAPeerAdminCred, getPeerRaw, StringComparison.Ordinal);

        var getRegResp = await adminA.GetAsync($"/api/v1/admin/users/{_tenantARegularUserId}");
        Assert.Equal(HttpStatusCode.OK, getRegResp.StatusCode);
        var getRegRaw = await getRegResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_tenantARegularCred, getRegRaw, StringComparison.Ordinal);

        // 4. Even SuperAdmin GET /users and GET /users/{id} MUST NOT return plaintext ApiKey
        var saListResp = await superAdmin.GetAsync("/api/v1/admin/users");
        Assert.Equal(HttpStatusCode.OK, saListResp.StatusCode);
        var saListRaw = await saListResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_superAdminCred, saListRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(_tenantAAdminCred, saListRaw, StringComparison.Ordinal);
        var saUsers = JsonSerializer.Deserialize<List<UserDto>>(saListRaw, WebJson)!;
        Assert.Contains(saUsers, u => u.Id == _superAdminUserId);
        Assert.All(saUsers, u => Assert.Null(u.ApiKey));

        // 5. Positive control: POST /generate-api-key for single-tenant regular user returns plaintext ONCE,
        // and subsequent GET returns ApiKey == null
        var genResp = await adminA.PostAsync($"/api/v1/admin/users/{_tenantARegularUserId}/generate-api-key", null);
        Assert.Equal(HttpStatusCode.OK, genResp.StatusCode);
        var genDoc = JsonDocument.Parse(await genResp.Content.ReadAsStringAsync());
        var issuedOnce = genDoc.RootElement.GetProperty("apiKey").GetString();
        Assert.NotNull(issuedOnce);
        Assert.StartsWith("ksh_", issuedOnce);

        var afterGenGet = await adminA.GetStringAsync($"/api/v1/admin/users/{_tenantARegularUserId}");
        Assert.DoesNotContain(issuedOnce!, afterGenGet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task B4_R9_C1_TenantAdmin_CannotMutateMultiTenantUserOrEnumerateForeignTenants()
    {
        using var adminA = CreateClient(_tenantAAdminCred);

        // Snapshot credentials before attempted mutations
        string privOriginalHash;
        string regOriginalHash;
        using (var db = CreateDb(_tenantAId))
        {
            privOriginalHash = (await db.Users.SingleAsync(u => u.Id == _multiTenantPrivUserId)).PasswordHash;
            regOriginalHash = (await db.Users.SingleAsync(u => u.Id == _multiTenantRegUserId)).PasswordHash;
        }

        foreach (var targetId in new[] { _multiTenantPrivUserId, _multiTenantRegUserId })
        {
            var keyResp = await adminA.PostAsync($"/api/v1/admin/users/{targetId}/generate-api-key", null);
            Assert.Equal(HttpStatusCode.Forbidden, keyResp.StatusCode);

            var pwResp = await adminA.PostAsJsonAsync($"/api/v1/admin/users/{targetId}/reset-password",
                new { newPassword = $"Reset-{Guid.NewGuid():N}!A1" });
            Assert.Equal(HttpStatusCode.Forbidden, pwResp.StatusCode);

            var putResp = await adminA.PutAsJsonAsync($"/api/v1/admin/users/{targetId}",
                new { displayName = "Hijacked", isActive = false });
            Assert.Equal(HttpStatusCode.Forbidden, putResp.StatusCode);

            var delResp = await adminA.DeleteAsync($"/api/v1/admin/users/{targetId}");
            Assert.Equal(HttpStatusCode.Forbidden, delResp.StatusCode);
        }

        // Verify neither multi-tenant user's global credentials or existence changed
        using (var db = CreateDb(_tenantAId))
        {
            var privAfter = await db.Users.SingleAsync(u => u.Id == _multiTenantPrivUserId);
            Assert.Equal(_multiTenantPrivCred, privAfter.ApiKey);
            Assert.Equal(privOriginalHash, privAfter.PasswordHash);
            Assert.True(privAfter.IsActive);

            var regAfter = await db.Users.SingleAsync(u => u.Id == _multiTenantRegUserId);
            Assert.Equal(_multiTenantRegCred, regAfter.ApiKey);
            Assert.Equal(regOriginalHash, regAfter.PasswordHash);
            Assert.True(regAfter.IsActive);
        }

        // GET /users/{id}/tenants for Tenant A Admin MUST ONLY return Tenant A membership (never Tenant B!)
        var tenantsResp = await adminA.GetAsync($"/api/v1/admin/users/{_multiTenantPrivUserId}/tenants");
        Assert.Equal(HttpStatusCode.OK, tenantsResp.StatusCode);
        var tenantsRaw = await tenantsResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(_tenantBId.ToString("D"), tenantsRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tenant B Secret Corp", tenantsRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tenant-b-secret", tenantsRaw, StringComparison.OrdinalIgnoreCase);

        var memberships = JsonSerializer.Deserialize<List<TenantMembershipDto>>(tenantsRaw, WebJson)!;
        Assert.Single(memberships);
        Assert.Equal(_tenantAId, memberships[0].TenantId);
    }

    [Fact]
    public async Task B4_R9_C1_TenantAdmin_CannotDemoteOrRemoveSuperAdminOrPeerAdminMemberships()
    {
        using var adminA = CreateClient(_tenantAAdminCred);

        // Attempt to demote or remove SuperAdmin membership in Tenant A
        var demoteSa = await adminA.PutAsJsonAsync(
            $"/api/v1/admin/users/{_superAdminUserId}/tenants/{_tenantAId}",
            new { role = UserRole.User });
        Assert.Equal(HttpStatusCode.Forbidden, demoteSa.StatusCode);

        var removeSa = await adminA.DeleteAsync(
            $"/api/v1/admin/users/{_superAdminUserId}/tenants/{_tenantAId}");
        Assert.Equal(HttpStatusCode.Forbidden, removeSa.StatusCode);

        // Attempt to demote or remove peer Admin membership in Tenant A
        var demotePeer = await adminA.PutAsJsonAsync(
            $"/api/v1/admin/users/{_tenantAPeerAdminUserId}/tenants/{_tenantAId}",
            new { role = UserRole.User });
        Assert.Equal(HttpStatusCode.Forbidden, demotePeer.StatusCode);

        var removePeer = await adminA.DeleteAsync(
            $"/api/v1/admin/users/{_tenantAPeerAdminUserId}/tenants/{_tenantAId}");
        Assert.Equal(HttpStatusCode.Forbidden, removePeer.StatusCode);

        // Verify memberships untouched in DB
        using var db = CreateDb(_tenantAId);
        var saMembership = await db.UserTenantMemberships.SingleAsync(
            m => m.UserId == _superAdminUserId && m.TenantId == _tenantAId);
        Assert.Equal(UserRole.SuperAdmin, saMembership.Role);

        var peerMembership = await db.UserTenantMemberships.SingleAsync(
            m => m.UserId == _tenantAPeerAdminUserId && m.TenantId == _tenantAId);
        Assert.Equal(UserRole.Admin, peerMembership.Role);
    }

    [Fact]
    public async Task B4_R9_C1_AdminEndpoints_EnforceActiveTenant_RejectMcpSandbox_AndPreserveMcpAuthApiKey()
    {
        // 1. Inactive tenant Admin denied across AdminEndpoints
        using var inactiveAdmin = CreateClient(_inactiveAdminCred);
        Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.GetAsync($"/api/v1/admin/users/{_inactiveRegularUserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.PostAsync($"/api/v1/admin/users/{_inactiveRegularUserId}/generate-api-key", null)).StatusCode);

        // 2. MCP-sandboxed Admin and SuperAdmin denied across AdminEndpoints
        using var sandboxedAdmin = CreateClient(_tenantAAdminCred, sandboxVaultId: _vaultA1Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedAdmin.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedAdmin.PostAsync($"/api/v1/admin/users/{_tenantARegularUserId}/generate-api-key", null)).StatusCode);

        using var sandboxedSuperAdmin = CreateClient(_superAdminCred, sandboxVaultId: _vaultA1Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSuperAdmin.GetAsync("/api/v1/admin/tenants")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedSuperAdmin.GetAsync("/api/v1/admin/users")).StatusCode);

        // 3. Internal MCP authenticate must still return existing persisted API key without rotating it
        using var mcpClient = _factory.CreateClient();
        mcpClient.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceMarker);
        var authResp = await mcpClient.PostAsJsonAsync("/api/v1/internal/mcp/authenticate", new
        {
            username = "ta-peer-admin",
            password = _initialUserCred
        });
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
        var authDoc = JsonDocument.Parse(await authResp.Content.ReadAsStringAsync());
        Assert.Equal(_tenantAPeerAdminCred, authDoc.RootElement.GetProperty("data").GetProperty("apiKey").GetString());
    }

    // =========================================================================
    // Finding 2 (B4-R9-C3 / B3-R9-C2): Self-Hosted Web SSO nOAuth / Email Verification,
    // Fail-Open tid, Inactive Tenant, Subject Overwrite & Internal SSO Config allowedTenantIds
    // =========================================================================

    [Fact]
    public async Task B4_R9_C3_ValidateIdToken_EnforcesEmailVerification_ConsumerMsa_AndFailClosedTid()
    {
        using var rsa = RSA.Create(2048);
        var kid = $"r9-kid-{Guid.NewGuid():N}";
        var signingKey = new RsaSecurityKey(rsa) { KeyId = kid };
        var jwksJson = BuildJwksJson(signingKey);
        var clientId = $"ms-client-{Guid.NewGuid():N}";
        var nonce = $"nonce-{Guid.NewGuid():N}";

        // --- A. Microsoft /common (unpinned): reject nOAuth unverified, explicit xms_edov=0, consumer MSA ---
        var attackerTid = Guid.NewGuid().ToString("D");
        var attackerIssuer = $"https://login.microsoftonline.com/{attackerTid}/v2.0";
        var commonSvc = CreateSsoService(
            new Dictionary<string, string?>
            {
                ["SSO:Enabled"] = "true",
                ["SSO:Microsoft:ClientId"] = clientId,
                ["SSO:Microsoft:ClientSecret"] = $"cred-{Guid.NewGuid():N}",
            },
            CreateMockOidcHttpFactory(MicrosoftCommonAuthority, jwksJson));

        SelfHostedSSOService.ClearOidcCache();

        // 1. Attacker Entra tenant nOAuth: no xms_edov, no email_verified -> MUST reject
        var unverifiedMsToken = MintIdToken(signingKey, attackerIssuer, clientId, nonce,
        [
            new Claim("sub", "attacker-sub-1"),
            new Claim("tid", attackerTid),
            new Claim("email", "victim@corp.example")
        ]);
        Assert.Null(await commonSvc.ValidateIdTokenAsync(unverifiedMsToken, "Microsoft", clientId, MicrosoftCommonAuthority, nonce));

        // 2. Explicit xms_edov=0 even with email_verified=true -> MUST reject
        var edovZeroToken = MintIdToken(signingKey, attackerIssuer, clientId, nonce,
        [
            new Claim("sub", "attacker-sub-2"),
            new Claim("tid", attackerTid),
            new Claim("email", "victim@corp.example"),
            new Claim("xms_edov", "0"),
            new Claim("email_verified", "true")
        ]);
        Assert.Null(await commonSvc.ValidateIdTokenAsync(edovZeroToken, "Microsoft", clientId, MicrosoftCommonAuthority, nonce));

        // 3. Consumer MSA without xms_edov=1 even if email_verified=true -> MUST reject
        var msaIssuer = $"https://login.microsoftonline.com/{MicrosoftConsumerTenantId}/v2.0";
        var consumerMsaToken = MintIdToken(signingKey, msaIssuer, clientId, nonce,
        [
            new Claim("sub", "msa-sub-1"),
            new Claim("tid", MicrosoftConsumerTenantId),
            new Claim("email", "victim@corp.example"),
            new Claim("email_verified", "true")
        ]);
        Assert.Null(await commonSvc.ValidateIdTokenAsync(consumerMsaToken, "Microsoft", clientId, MicrosoftCommonAuthority, nonce));

        // 4. Positive control: Microsoft /common with xms_edov=1 -> ACCEPTED
        var verifiedEdovToken = MintIdToken(signingKey, attackerIssuer, clientId, nonce,
        [
            new Claim("sub", "legit-sub-1"),
            new Claim("tid", attackerTid),
            new Claim("email", "alice@verified-corp.example"),
            new Claim("xms_edov", "1")
        ]);
        var validatedVerified = await commonSvc.ValidateIdTokenAsync(verifiedEdovToken, "Microsoft", clientId, MicrosoftCommonAuthority, nonce);
        Assert.NotNull(validatedVerified);
        Assert.Equal("alice@verified-corp.example", validatedVerified!.Email);

        // --- B. Google: strictly require email_verified == "true" ---
        var googleClientId = $"google-client-{Guid.NewGuid():N}";
        var googleSvc = CreateSsoService(
            new Dictionary<string, string?>
            {
                ["SSO:Enabled"] = "true",
                ["SSO:Google:ClientId"] = googleClientId,
                ["SSO:Google:ClientSecret"] = $"cred-{Guid.NewGuid():N}",
            },
            CreateMockOidcHttpFactory(GoogleAuthority, jwksJson));

        var googleMissingVerified = MintIdToken(signingKey, GoogleAuthority, googleClientId, nonce,
        [
            new Claim("sub", "g-sub-1"),
            new Claim("email", "victim@gmail.example")
        ]);
        Assert.Null(await googleSvc.ValidateIdTokenAsync(googleMissingVerified, "Google", googleClientId, GoogleAuthority, nonce));

        var googleFalseVerified = MintIdToken(signingKey, GoogleAuthority, googleClientId, nonce,
        [
            new Claim("sub", "g-sub-2"),
            new Claim("email", "victim@gmail.example"),
            new Claim("email_verified", "false")
        ]);
        Assert.Null(await googleSvc.ValidateIdTokenAsync(googleFalseVerified, "Google", googleClientId, GoogleAuthority, nonce));

        var googleTrueVerified = MintIdToken(signingKey, GoogleAuthority, googleClientId, nonce,
        [
            new Claim("sub", "g-sub-3"),
            new Claim("email", "alice@gmail.example"),
            new Claim("email_verified", "true")
        ]);
        var googleOk = await googleSvc.ValidateIdTokenAsync(googleTrueVerified, "Google", googleClientId, GoogleAuthority, nonce);
        Assert.NotNull(googleOk);

        // --- C. Pinned Microsoft DirectoryTenantId: missing tid MUST fail closed (closes :387 bypass) ---
        var pinnedTid1 = Guid.NewGuid().ToString("D");
        var pinnedTid2 = Guid.NewGuid().ToString("D");
        var pinnedSvc = CreateSsoService(
            new Dictionary<string, string?>
            {
                ["SSO:Enabled"] = "true",
                ["SSO:Microsoft:ClientId"] = clientId,
                ["SSO:Microsoft:DirectoryTenantId"] = $"{pinnedTid1},{pinnedTid2}",
            },
            CreateMockOidcHttpFactory(MicrosoftCommonAuthority, jwksJson));

        var missingTidToken = MintIdToken(signingKey, $"https://login.microsoftonline.com/{pinnedTid1}/v2.0", clientId, nonce,
        [
            new Claim("sub", "no-tid-sub"),
            new Claim("email", "attacker@corp.example"),
            new Claim("xms_edov", "1")
            // NO tid claim! Previously passed line 387 because !string.IsNullOrEmpty(tidValue) was false!
        ]);
        Assert.Null(await pinnedSvc.ValidateIdTokenAsync(missingTidToken, "Microsoft", clientId, MicrosoftCommonAuthority, nonce));

        var foreignTidToken = MintIdToken(signingKey, attackerIssuer, clientId, nonce,
        [
            new Claim("sub", "foreign-tid-sub"),
            new Claim("tid", attackerTid),
            new Claim("email", "attacker@corp.example"),
            new Claim("xms_edov", "1")
        ]);
        Assert.Null(await pinnedSvc.ValidateIdTokenAsync(foreignTidToken, "Microsoft", clientId, MicrosoftCommonAuthority, nonce));

        var pinnedOkToken = MintIdToken(signingKey, $"https://login.microsoftonline.com/{pinnedTid1}/v2.0", clientId, nonce,
        [
            new Claim("sub", "pinned-sub"),
            new Claim("tid", pinnedTid1),
            new Claim("email", "corpuser@corp.example")
        ]);
        Assert.NotNull(await pinnedSvc.ValidateIdTokenAsync(pinnedOkToken, "Microsoft", clientId, MicrosoftCommonAuthority, nonce));
    }

    [Fact]
    public async Task B4_R9_C3_FindOrCreateUser_RejectsInactiveTenant_SubjectOverwrite_AndUnpinnedPrivilegedOrPasswordLinking()
    {
        using var db = CreateDb(_tenantAId);

        // Seed bound user for subject-overwrite test
        var boundUser = new User
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantAId,
            Username = "bound-sso-user",
            Email = "bound@corp.example",
            PasswordHash = "SSO_ONLY_NO_PASSWORD",
            Role = UserRole.User,
            IsActive = true,
            OAuthProvider = "Microsoft",
            OAuthSubjectId = "original-bound-subject",
            OAuthEmail = "bound@corp.example"
        };
        // Seed inactive-tenant user with OAuthSubjectId bound
        var inactiveSsoUser = new User
        {
            Id = Guid.NewGuid(),
            TenantId = _inactiveTenantId,
            Username = "inactive-sso-user",
            Email = "inactive-sso@corp.example",
            PasswordHash = "SSO_ONLY_NO_PASSWORD",
            Role = UserRole.User,
            IsActive = true,
            OAuthProvider = "Microsoft",
            OAuthSubjectId = "inactive-tenant-sub",
            OAuthEmail = "inactive-sso@corp.example"
        };
        db.Users.AddRange(boundUser, inactiveSsoUser);
        await db.SaveChangesAsync();

        var unpinnedSvc = CreateSsoServiceWithDb(db, new Dictionary<string, string?>
        {
            ["SSO:Enabled"] = "true",
            ["SSO:AutoProvisionUsers"] = "false",
            ["SSO:Microsoft:ClientId"] = "ms-client-id",
            ["SSO:Microsoft:ClientSecret"] = $"cred-{Guid.NewGuid():N}",
        });

        // 1. Inactive tenant user MUST be rejected (by subject AND by email)
        var (inactiveBySub, _) = await unpinnedSvc.FindOrCreateUserAsync(new ValidatedTokenClaims
        {
            SubjectId = "inactive-tenant-sub",
            Email = "inactive-sso@corp.example"
        }, "Microsoft");
        Assert.Null(inactiveBySub);

        var (inactiveByEmail, _) = await unpinnedSvc.FindOrCreateUserAsync(new ValidatedTokenClaims
        {
            SubjectId = "other-sub",
            Email = "in-user@corp.example"
        }, "Microsoft");
        Assert.Null(inactiveByEmail);

        // 2. Existing bound OAuthSubjectId MUST NOT be silently overwritten by a different subject
        var (overwriteAttempt, _) = await unpinnedSvc.FindOrCreateUserAsync(new ValidatedTokenClaims
        {
            SubjectId = "attacker-replacement-sub",
            Email = "bound@corp.example"
        }, "Microsoft");
        Assert.Null(overwriteAttempt);
        var boundAfter = await db.Users.AsNoTracking().SingleAsync(u => u.Id == boundUser.Id);
        Assert.Equal("original-bound-subject", boundAfter.OAuthSubjectId);

        // 3. Unpinned /common Entra MUST NOT link/take over existing SuperAdmin, Admin, or password-authenticated User without verified email / pinned tenant
        var (saTakeover, _) = await unpinnedSvc.FindOrCreateUserAsync(new ValidatedTokenClaims
        {
            SubjectId = "attacker-sa-sub",
            Email = "superadmin@corp.example",
            TenantId = Guid.NewGuid().ToString("D")
        }, "Microsoft");
        Assert.Null(saTakeover);
        Assert.Null((await db.Users.AsNoTracking().SingleAsync(u => u.Id == _superAdminUserId)).OAuthSubjectId);

        var (pwUserTakeover, _) = await unpinnedSvc.FindOrCreateUserAsync(new ValidatedTokenClaims
        {
            SubjectId = "attacker-reg-sub",
            Email = "ta-regular@corp.example",
            TenantId = Guid.NewGuid().ToString("D")
        }, "Microsoft");
        Assert.Null(pwUserTakeover);
        Assert.Null((await db.Users.AsNoTracking().SingleAsync(u => u.Id == _tenantARegularUserId)).OAuthSubjectId);
    }

    [Fact]
    public async Task B3_R9_C2_InternalMcpGetSSOConfig_EmitsAllowedTenantIds_FromDirectoryTenantId()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceMarker);

        var resp = await client.GetAsync("/api/v1/internal/sso/config");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var providers = doc.RootElement.GetProperty("data").GetProperty("providers");
        var msProvider = providers.EnumerateArray().Single(p => p.GetProperty("provider").GetString() == "Microsoft");

        Assert.True(msProvider.TryGetProperty("allowedTenantIds", out var allowedEl),
            "Internal /api/v1/internal/sso/config MUST emit allowedTenantIds for Microsoft provider");
        var allowed = allowedEl.EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(2, allowed.Count);
        Assert.Contains(_corpEntraTid1, allowed);
        Assert.Contains(_corpEntraTid2, allowed);
    }

    [Theory]
    [InlineData("common")]
    [InlineData("organizations")]
    [InlineData("consumers")]
    public async Task B3_R9_C2_InternalMcpGetSSOConfig_WildcardDirectoryTenantId_EmitsEmptyAllowedTenantIds(string wildcardTenant)
    {
        using var wildcardFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", $"legacy_wc_{Guid.NewGuid():N}");
            builder.UseSetting("SelfHosted:JwtSecret", _jwtMarker);
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", _directory);
            builder.UseSetting("MCP:ServiceKey", _serviceMarker);
            builder.UseSetting("SSO:Enabled", "true");
            builder.UseSetting("SSO:Microsoft:ClientId", "r9-wc-ms-client-id");
            builder.UseSetting("SSO:Microsoft:DirectoryTenantId", wildcardTenant);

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
            });
        });

        using var client = wildcardFactory.CreateClient();
        client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceMarker);

        var resp = await client.GetAsync("/api/v1/internal/sso/config");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var msProvider = doc.RootElement.GetProperty("data").GetProperty("providers")
            .EnumerateArray().Single(p => p.GetProperty("provider").GetString() == "Microsoft");
        var allowed = msProvider.GetProperty("allowedTenantIds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Empty(allowed);
    }

    // =========================================================================
    // Finding 3 (B4-R9-H1 / B1-R9-H1): Vault-Restricted Admin Self-Escalation &
    // Global Single-Row UserPermissions Cross-Tenant Vault-RBAC Bypass
    // =========================================================================

    [Fact]
    public async Task B4_R9_H1_VaultRestrictedAdmin_CannotSelfEscalate_OrMutatePeers_AndSandboxAndInactiveTenantBlocked()
    {
        using var restrictedAdmin = CreateClient(_tenantARestrictedAdminCred);
        using var adminA = CreateClient(_tenantAAdminCred);
        using var sandboxedAdmin = CreateClient(_tenantAAdminCred, sandboxVaultId: _vaultA1Id);
        using var inactiveAdmin = CreateClient(_inactiveAdminCred);

        // 1. Vault-restricted Admin MUST NOT self-escalate via PUT /permissions or grant VaultA2 via POST / or /batch
        var selfEscalatePerm = await restrictedAdmin.PutAsJsonAsync(
            $"/api/v1/admin/users/{_tenantARestrictedAdminUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = true, canCreateVaults = true });
        Assert.Equal(HttpStatusCode.Forbidden, selfEscalatePerm.StatusCode);

        var selfGrantVault = await restrictedAdmin.PostAsJsonAsync(
            $"/api/v1/admin/users/{_tenantARestrictedAdminUserId}/vault-access/",
            new { vaultId = _vaultA2Id, canRead = true, canWrite = true, canDelete = true, canManage = true });
        Assert.Equal(HttpStatusCode.Forbidden, selfGrantVault.StatusCode);

        var grantOtherVault = await restrictedAdmin.PostAsJsonAsync(
            $"/api/v1/admin/users/{_tenantARegularUserId}/vault-access/",
            new { vaultId = _vaultA2Id, canRead = true, canWrite = true });
        Assert.Equal(HttpStatusCode.Forbidden, grantOtherVault.StatusCode);

        var batchGrant = await restrictedAdmin.PostAsJsonAsync(
            $"/api/v1/admin/users/{_tenantARegularUserId}/vault-access/batch",
            new { grants = new[] { new { vaultId = _vaultA2Id, canRead = true, canWrite = true, canDelete = false, canManage = false } } });
        Assert.Equal(HttpStatusCode.Forbidden, batchGrant.StatusCode);

        // Confirm restricted admin's permissions are STILL false in DB
        using (var db = CreateDb(_tenantAId))
        {
            var perm = await db.UserPermissions.SingleAsync(
                p => p.TenantId == _tenantAId && p.UserId == _tenantARestrictedAdminUserId);
            Assert.False(perm.HasAllVaultsAccess);
        }

        // 2. Unrestricted Tenant A Admin MUST NOT mutate self, SuperAdmin, or peer Admin permissions
        Assert.Equal(HttpStatusCode.Forbidden, (await adminA.PutAsJsonAsync(
            $"/api/v1/admin/users/{_tenantAAdminUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = false, canCreateVaults = false })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await adminA.PutAsJsonAsync(
            $"/api/v1/admin/users/{_superAdminUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = false, canCreateVaults = false })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await adminA.PutAsJsonAsync(
            $"/api/v1/admin/users/{_tenantAPeerAdminUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = false, canCreateVaults = false })).StatusCode);

        // 3. MCP-sandboxed Admin and Inactive Tenant Admin MUST be rejected (403)
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedAdmin.GetAsync(
            $"/api/v1/admin/users/{_tenantARegularUserId}/vault-access/permissions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxedAdmin.PutAsJsonAsync(
            $"/api/v1/admin/users/{_tenantARegularUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = false, canCreateVaults = false })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.PutAsJsonAsync(
            $"/api/v1/admin/users/{_inactiveRegularUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = false, canCreateVaults = false })).StatusCode);

        // 4. Positive control: Unrestricted active Tenant A Admin CAN manage regular user permissions in Tenant A
        var okResp = await adminA.PutAsJsonAsync(
            $"/api/v1/admin/users/{_tenantARegularUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = false, canCreateVaults = false });
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
    }

    [Fact]
    public async Task B1_R9_H1_UserPermissions_CompositeTenantUserIndex_IsolatesMultiTenantVaultRbac()
    {
        // 1. Verify EF Core model defines composite unique index on (TenantId, UserId) for UserPermissions
        using (var db = CreateDb(_tenantAId))
        {
            var entityType = db.Model.FindEntityType(typeof(UserPermissions))!;
            var uniqueIndexes = entityType.GetIndexes().Where(i => i.IsUnique).ToList();
            Assert.Contains(uniqueIndexes, idx =>
                idx.Properties.Select(p => p.Name).SequenceEqual(new[] { nameof(UserPermissions.TenantId), nameof(UserPermissions.UserId) }));
            Assert.DoesNotContain(uniqueIndexes, idx =>
                idx.Properties.Select(p => p.Name).SequenceEqual(new[] { nameof(UserPermissions.UserId) }));
        }

        // 2. Multi-tenant user `_multiTenantRegUserId` is restricted in Tenant A (HasAllVaultsAccess=false, only VaultA1).
        // Tenant B's Admin enables HasAllVaultsAccess=true for them in Tenant B!
        // MUST create a separate Tenant B row and MUST NOT overwrite Tenant A's restriction!
        using var adminB = CreateClient(_tenantBAdminCred);
        var setInTenantB = await adminB.PutAsJsonAsync(
            $"/api/v1/admin/users/{_multiTenantRegUserId}/vault-access/permissions",
            new { hasAllVaultsAccess = true, canCreateVaults = true });
        Assert.Equal(HttpStatusCode.OK, setInTenantB.StatusCode);

        using (var dbA = CreateDb(_tenantAId))
        {
            var rows = await dbA.UserPermissions
                .Where(p => p.UserId == _multiTenantRegUserId)
                .ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.False(rows.Single(r => r.TenantId == _tenantAId).HasAllVaultsAccess);
            Assert.True(rows.Single(r => r.TenantId == _tenantBId).HasAllVaultsAccess);

            var svcA = new VaultAccessService(dbA);
            Assert.False(await svcA.HasAllVaultsAccessAsync(_multiTenantRegUserId));
            Assert.True(await svcA.HasVaultAccessAsync(_multiTenantRegUserId, _vaultA1Id));
            Assert.False(await svcA.HasVaultAccessAsync(_multiTenantRegUserId, _vaultA2Id));
            var accessibleA = await svcA.GetAccessibleVaultIdsAsync(_multiTenantRegUserId, _tenantAId);
            Assert.Single(accessibleA);
            Assert.Contains(_vaultA1Id, accessibleA);
        }

        using (var dbB = CreateDb(_tenantBId))
        {
            var svcB = new VaultAccessService(dbB);
            Assert.True(await svcB.HasAllVaultsAccessAsync(_multiTenantRegUserId));
            var accessibleB = await svcB.GetAccessibleVaultIdsAsync(_multiTenantRegUserId, _tenantBId);
            Assert.Contains(_vaultB1Id, accessibleB);
            Assert.Contains(_vaultB2Id, accessibleB);
        }

        // 3. Multi-tenant user `_multiTenantUnsetUserId` has HasAllVaultsAccess=true in Tenant A,
        // and NO UserPermissions row in Tenant B -> MUST NOT automatically get all vaults in Tenant B!
        using (var dbA = CreateDb(_tenantAId))
        {
            var svcA = new VaultAccessService(dbA);
            Assert.True(await svcA.HasAllVaultsAccessAsync(_multiTenantUnsetUserId));
        }

        using (var dbB = CreateDb(_tenantBId))
        {
            var svcB = new VaultAccessService(dbB);
            Assert.False(await svcB.HasAllVaultsAccessAsync(_multiTenantUnsetUserId));
            Assert.False(await svcB.HasVaultAccessAsync(_multiTenantUnsetUserId, _vaultB1Id));
            Assert.Empty(await svcB.GetAccessibleVaultIdsAsync(_multiTenantUnsetUserId, _tenantBId));
        }

        // And GET /permissions from Tenant B Admin reflects false (not backward-compat true!)
        var getUnsetInB = await adminB.GetFromJsonAsync<UserPermissionsDto>(
            $"/api/v1/admin/users/{_multiTenantUnsetUserId}/vault-access/permissions");
        Assert.NotNull(getUnsetInB);
        Assert.False(getUnsetInB!.HasAllVaultsAccess);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private SelfHostedSSOService CreateSsoService(
        Dictionary<string, string?> configData,
        IHttpClientFactory httpClientFactory)
    {
        var db = CreateDb(_tenantAId);
        return CreateSsoServiceWithDb(db, configData, httpClientFactory);
    }

    private SelfHostedSSOService CreateSsoServiceWithDb(
        SelfHostedDbContext db,
        Dictionary<string, string?> configData,
        IHttpClientFactory? httpClientFactory = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(configData).Build();
        var options = Options.Create(new SelfHostedOptions
        {
            TenantId = _tenantAId,
            JwtSecret = _jwtMarker,
            JwtExpirationMinutes = 60,
            JwtIssuer = "test-issuer"
        });
        httpClientFactory ??= Substitute.For<IHttpClientFactory>();
        return new SelfHostedSSOService(db, config, httpClientFactory, NullLogger<SelfHostedSSOService>.Instance, options);
    }

    private static IHttpClientFactory CreateMockOidcHttpFactory(string authority, string jwksJson)
    {
        var baseUrl = authority.TrimEnd('/');
        var discoveryUrl = baseUrl + "/.well-known/openid-configuration";
        var jwksUrl = baseUrl + "/jwks";
        var discoveryJson = JsonSerializer.Serialize(new
        {
            issuer = baseUrl,
            authorization_endpoint = baseUrl + "/authorize",
            token_endpoint = baseUrl + "/token",
            jwks_uri = jwksUrl
        });

        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new StubOidcHandler(discoveryUrl, discoveryJson, jwksUrl, jwksJson)));
        factory.CreateClient().Returns(_ => new HttpClient(new StubOidcHandler(discoveryUrl, discoveryJson, jwksUrl, jwksJson)));
        return factory;
    }

    private static string BuildJwksJson(RsaSecurityKey signingKey)
    {
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(signingKey);
        return JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = jwk.Kty,
                    use = "sig",
                    kid = jwk.Kid,
                    alg = SecurityAlgorithms.RsaSha256,
                    n = jwk.N,
                    e = jwk.E
                }
            }
        });
    }

    private static string MintIdToken(
        RsaSecurityKey signingKey, string issuer, string audience, string nonce, IEnumerable<Claim> extraClaims)
    {
        var claims = new List<Claim> { new("nonce", nonce) };
        claims.AddRange(extraClaims);
        var creds = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256);
        var jwt = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private sealed class StubOidcHandler(string discoveryUrl, string discoveryJson, string jwksUrl, string jwksJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString();
            if (url == discoveryUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(discoveryJson, Encoding.UTF8, "application/json") });
            if (url == jwksUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(jwksJson, Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class ContextFactory(DbContextOptions<SelfHostedDbContext> options, ITenantProvider tenantProvider)
        : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider);
    }
}
