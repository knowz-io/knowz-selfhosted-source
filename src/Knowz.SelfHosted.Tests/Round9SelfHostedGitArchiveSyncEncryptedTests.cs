using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Knowz.Core.Configuration;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.Core.Portability;
using Knowz.SelfHosted.API.Endpoints;
using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Application.Services.GitCommitHistory;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using LibGit2Sharp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 9 Boundary 4 security tests closing:
/// - B4-R9-C2 [CRITICAL]: Self-Hosted GitSync arbitrary file read (git symlinks + unvalidated local/SSRF repo URL)
/// - B4-R9-H2 [HIGH]: Archive export &amp; import bypass (vault-restricted admin, MCP sandbox, suspended tenant)
/// - B4-R9-H3 [HIGH]: Sync platform browse &amp; PlatformConnection authorization + SyncCallerVaultAccess sandbox/tenant
/// - B4-R9-H4 [HIGH]: Encrypted vault/graph/file/attachment .All multi-vault write + MCP sandbox enforcement
/// - B4-R9-H5 [HIGH]: VaultScopedExportService soft-delete, comment visibility, file custody, co-located protected vault, commit targets
/// </summary>
public sealed class Round9SelfHostedGitArchiveSyncEncryptedTests : IDisposable
{
    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceHeader = "X-Service-Key";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r9_4b_{Guid.NewGuid():N}");
    private readonly string _serviceMarker = $"sh_r9_svc_{Guid.NewGuid():N}";
    private readonly string _adminCred = $"ksh_r9_adm_{Guid.NewGuid():N}";
    private readonly string _restrictedAdminCred = $"ksh_r9_radm_{Guid.NewGuid():N}";
    private readonly string _noCreateAdminCred = $"ksh_r9_ncadm_{Guid.NewGuid():N}";
    private readonly string _regularUserCred = $"ksh_r9_usr_{Guid.NewGuid():N}";
    private readonly string _restrictedUserCred = $"ksh_r9_rusr_{Guid.NewGuid():N}";
    private readonly string _inactiveAdminCred = $"ksh_r9_inact_{Guid.NewGuid():N}";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _inactiveTenantId = Guid.NewGuid();

    private readonly Guid _adminUserId = Guid.NewGuid();
    private readonly Guid _restrictedAdminUserId = Guid.NewGuid();
    private readonly Guid _noCreateAdminUserId = Guid.NewGuid();
    private readonly Guid _regularUserId = Guid.NewGuid();
    private readonly Guid _restrictedUserId = Guid.NewGuid();
    private readonly Guid _inactiveAdminUserId = Guid.NewGuid();

    private readonly Guid _vaultAId = Guid.NewGuid();
    private readonly Guid _vaultBId = Guid.NewGuid();
    private readonly Guid _inactiveVaultId = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly IPlatformSyncClient _mockPlatformClient = Substitute.For<IPlatformSyncClient>();
    private readonly IPlatformConnectionService _mockConnectionService = Substitute.For<IPlatformConnectionService>();

    public Round9SelfHostedGitArchiveSyncEncryptedTests()
    {
        Directory.CreateDirectory(_directory);
        var dbName = $"sh_r9_4b_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var legacyMarker = $"legacy_r9_{Guid.NewGuid():N}";
        var jwtMarker = $"synthetic-jwt-marker-{Guid.NewGuid():N}";

        _mockPlatformClient.ListPlatformVaultsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformVaultListDto([new PlatformVaultDto(Guid.NewGuid(), "Remote Vault", null, 1, DateTime.UtcNow)], 1));
        _mockPlatformClient.ListPlatformKnowledgeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformKnowledgeListDto([], 1, 50, 0));
        _mockPlatformClient.GetPlatformKnowledgeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformKnowledgeDetailDto(Guid.NewGuid(), "Remote Item", "Remote Body", null, null, DateTime.UtcNow, null));

        var connectionDto = new PlatformConnectionDto(
            Guid.NewGuid(), "https://api.knowz.io", "Cloud", true, "kz_****1234",
            null, null, PlatformConnectionTestStatus.Ok, null, DateTime.UtcNow);
        _mockConnectionService.ResolveForOutboundCallAsync(Arg.Any<CancellationToken>())
            .Returns(("https://api.knowz.io", $"cred_{Guid.NewGuid():N}"));
        _mockConnectionService.ResolveForOutboundCallAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(("https://api.knowz.io", $"cred_{Guid.NewGuid():N}"));
        _mockConnectionService.GetAsync(Arg.Any<CancellationToken>()).Returns(connectionDto);
        _mockConnectionService.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(connectionDto);
        _mockConnectionService.ListAsync(Arg.Any<CancellationToken>()).Returns([connectionDto]);
        _mockConnectionService.UpsertAsync(Arg.Any<UpsertPlatformConnectionRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(connectionDto);
        _mockConnectionService.CreateAsync(Arg.Any<UpsertPlatformConnectionRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(connectionDto);
        _mockConnectionService.UpdateAsync(Arg.Any<Guid>(), Arg.Any<UpsertPlatformConnectionRequest>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(connectionDto);
        _mockConnectionService.DeleteByIdAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        _mockConnectionService.TestAsync(Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformConnectionTestResult(PlatformConnectionTestStatus.Ok, null, Guid.NewGuid(), "1"));
        _mockConnectionService.TestByIdAsync(Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformConnectionTestResult(PlatformConnectionTestStatus.Ok, null, Guid.NewGuid(), "1"));
        _mockConnectionService.TestCandidateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformConnectionTestResult(PlatformConnectionTestStatus.Ok, null, Guid.NewGuid(), "1"));

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", legacyMarker);
            builder.UseSetting("SelfHosted:JwtSecret", jwtMarker);
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", _directory);
            builder.UseSetting("MCP:ServiceKey", _serviceMarker);

            builder.ConfigureServices(services =>
            {
                foreach (var bgType in new[] { typeof(EnrichmentBackgroundService), typeof(GitSyncBackgroundService), typeof(PlatformConnectionMigrationService) })
                {
                    var d = services.SingleOrDefault(x => x.ImplementationType == bgType);
                    if (d != null) services.Remove(d);
                }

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
                services.AddSingleton(_mockPlatformClient);
                services.RemoveAll<IPlatformConnectionService>();
                services.AddSingleton(_mockConnectionService);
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
        using var db = CreateDb(_tenantId, _adminUserId);

        db.Tenants.AddRange(
            new Tenant { Id = _tenantId, Name = "R9 Active", Slug = "r9-active", IsActive = true },
            new Tenant { Id = _inactiveTenantId, Name = "R9 Inactive", Slug = "r9-inactive", IsActive = false });

        db.Users.AddRange(
            new User { Id = _adminUserId, TenantId = _tenantId, Username = "r9-admin", ApiKey = _adminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _restrictedAdminUserId, TenantId = _tenantId, Username = "r9-radm", ApiKey = _restrictedAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _noCreateAdminUserId, TenantId = _tenantId, Username = "r9-ncadm", ApiKey = _noCreateAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _regularUserId, TenantId = _tenantId, Username = "r9-user", ApiKey = _regularUserCred, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _restrictedUserId, TenantId = _tenantId, Username = "r9-ruser", ApiKey = _restrictedUserCred, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _inactiveAdminUserId, TenantId = _inactiveTenantId, Username = "r9-inact", ApiKey = _inactiveAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true });

        db.UserTenantMemberships.AddRange(
            new UserTenantMembership { TenantId = _tenantId, UserId = _adminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantId, UserId = _restrictedAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantId, UserId = _noCreateAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantId, UserId = _regularUserId, Role = UserRole.User, IsActive = true },
            new UserTenantMembership { TenantId = _tenantId, UserId = _restrictedUserId, Role = UserRole.User, IsActive = true },
            new UserTenantMembership { TenantId = _inactiveTenantId, UserId = _inactiveAdminUserId, Role = UserRole.Admin, IsActive = true });

        db.UserPermissions.AddRange(
            new UserPermissions { UserId = _adminUserId, TenantId = _tenantId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { UserId = _restrictedAdminUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _noCreateAdminUserId, TenantId = _tenantId, HasAllVaultsAccess = true, CanCreateVaults = false },
            new UserPermissions { UserId = _regularUserId, TenantId = _tenantId, HasAllVaultsAccess = true, CanCreateVaults = false },
            new UserPermissions { UserId = _restrictedUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _inactiveAdminUserId, TenantId = _inactiveTenantId, HasAllVaultsAccess = true, CanCreateVaults = true });

        db.UserVaultAccess.AddRange(
            new UserVaultAccess { TenantId = _tenantId, UserId = _restrictedAdminUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanDelete = true, CanManage = true },
            new UserVaultAccess { TenantId = _tenantId, UserId = _restrictedUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanDelete = true, CanManage = false });

        db.Vaults.AddRange(
            new Vault { Id = _vaultAId, TenantId = _tenantId, Name = "Vault A", IsDefault = true },
            new Vault { Id = _vaultBId, TenantId = _tenantId, Name = "Vault B" },
            new Vault { Id = _inactiveVaultId, TenantId = _inactiveTenantId, Name = "Inactive Vault", IsDefault = true });

        db.SaveChanges();
    }

    private HttpClient CreateClient(string cred, Guid? sandboxVaultId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", cred);
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(ServiceHeader, _serviceMarker);
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        }
        return client;
    }

    // =========================================================================
    // Finding 1 (B4-R9-C2 CRITICAL): Self-Hosted GitSync SSRF/Local URL & Symlink Read
    // =========================================================================

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("file:///etc/passwd")]
    [InlineData("file:///tmp/local-repo")]
    [InlineData("ssh://git@github.com/org/repo.git")]
    [InlineData("git://github.com/org/repo.git")]
    [InlineData("http://127.0.0.1/repo.git")]
    [InlineData("https://localhost/repo.git")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.0.0.1/internal/repo.git")]
    [InlineData("http://172.16.0.5/internal/repo.git")]
    [InlineData("http://192.168.1.10/internal/repo.git")]
    [InlineData("http://[::1]/repo.git")]
    [InlineData("http://[::ffff:169.254.169.254]/repo.git")]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/")]
    [InlineData("http://0.0.0.0/repo.git")]
    public async Task B4_R9_C2_GitSyncEndpoints_RejectsDisallowedOrSsrfRepositoryUrls_With400(string badUrl)
    {
        using var admin = CreateClient(_adminCred);
        var resp = await admin.PostAsJsonAsync($"/api/v1/vaults/{_vaultAId}/git-sync", new ConfigureGitSyncRequest
        {
            Url = badUrl,
            Branch = "main"
        });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        using var db = CreateDb(_tenantId);
        Assert.False(await db.GitRepositories.IgnoreQueryFilters().AnyAsync(g => g.VaultId == _vaultAId && g.RepositoryUrl == badUrl));
    }

    [Fact]
    public async Task B4_R9_C2_GitSyncEndpoints_AllowsValidHttpsRepositoryUrl_PositiveControl()
    {
        using var admin = CreateClient(_adminCred);
        var resp = await admin.PostAsJsonAsync($"/api/v1/vaults/{_vaultAId}/git-sync", new ConfigureGitSyncRequest
        {
            Url = "https://git.example.com/org/legit-repo.git",
            Branch = "main"
        });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task B4_R9_C2_GitSyncService_RejectsLocalAndSsrfUrls_AndBlocksGitAndOsSymlinkReads()
    {
        var tenantId = Guid.NewGuid();
        var vaultId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r9_gitsync_sym_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var outsideDir = Path.Combine(_directory, $"outside_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDir);
        var outsideSecretMarker = $"OUTSIDE_HOST_CONFIDENTIAL_{Guid.NewGuid():N}";
        var outsideNestedMarker = $"OUTSIDE_NESTED_CONFIDENTIAL_{Guid.NewGuid():N}";
        var outsideFile = Path.Combine(outsideDir, "host-secret.txt");
        var outsideNestedFile = Path.Combine(outsideDir, "nested.md");
        await File.WriteAllTextAsync(outsideFile, outsideSecretMarker);
        await File.WriteAllTextAsync(outsideNestedFile, outsideNestedMarker);

        var repoPath = Path.Combine(_directory, $"malicious_repo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoPath);
        Repository.Init(repoPath);
        using (var git = new Repository(repoPath))
        {
            var sig = new Signature("Attacker", "attacker@example.com", DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(repoPath, "legit.md"), "SAFE_LEGIT_CONTENT");
            File.CreateSymbolicLink(Path.Combine(repoPath, "leak-file.md"), outsideFile);
            Directory.CreateSymbolicLink(Path.Combine(repoPath, "escape-dir"), outsideDir);
            Commands.Stage(git, "*");
            var commit = git.Commit("add symlinks and legit file", sig, sig);
            if (!string.Equals(git.Head.FriendlyName, "main", StringComparison.Ordinal))
            {
                var mainBranch = git.CreateBranch("main", commit);
                Commands.Checkout(git, mainBranch);
            }
        }

        await using var db = new SelfHostedDbContext(options, tp, new TestActor(Guid.NewGuid()));
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Sym Tenant", Slug = "sym-t", IsActive = true });
        db.Vaults.Add(new Vault { Id = vaultId, TenantId = tenantId, Name = "Sym Vault" });
        await db.SaveChangesAsync();

        var service = new GitSyncService(
            db, tp, new EphemeralDataProtectionProvider(),
            Channel.CreateUnbounded<GitSyncWorkItem>(),
            Substitute.For<IEnrichmentOutboxWriter>(),
            Substitute.For<IGitCommitHistoryService>(),
            NullLogger<GitSyncService>.Instance);

        // 1. Default service rejects local path / file:// / SSRF at ConfigureAsync
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfigureAsync(vaultId, repoPath, "main", null, null, ct: CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfigureAsync(vaultId, $"file://{repoPath}", "main", null, null, ct: CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfigureAsync(vaultId, "http://169.254.169.254/latest/meta-data", "main", null, null, ct: CancellationToken.None));

        // 2. Default service ALSO refuses to execute a pre-seeded local/file/SSRF repo row (defense-in-depth)
        var gitRepo = new GitRepository
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            VaultId = vaultId,
            RepositoryUrl = repoPath,
            Branch = "main",
            Status = "NotSynced"
        };
        db.GitRepositories.Add(gitRepo);
        await db.SaveChangesAsync();

        await service.ExecuteSyncAsync(vaultId, CancellationToken.None);
        var repoAfterBlocked = await db.GitRepositories.IgnoreQueryFilters().SingleAsync(g => g.Id == gitRepo.Id);
        Assert.Equal("Failed", repoAfterBlocked.Status);
        Assert.Empty(await db.KnowledgeItems.IgnoreQueryFilters().Where(k => k.TenantId == tenantId).ToListAsync());

        // 3. Even when local test repo cloning is permitted (unit test harness simulating a remote repo with symlinks),
        //    symlink files and symlink directories MUST NEVER be read or ingested!
        var testLocalService = new GitSyncService(
            db, tp, new EphemeralDataProtectionProvider(),
            Channel.CreateUnbounded<GitSyncWorkItem>(),
            Substitute.For<IEnrichmentOutboxWriter>(),
            Substitute.For<IGitCommitHistoryService>(),
            NullLogger<GitSyncService>.Instance)
        {
            AllowLocalRepositoryUrlsForTests = true
        };

        await testLocalService.ExecuteSyncAsync(vaultId, CancellationToken.None);

        var itemsAfterGitSync = await db.KnowledgeItems.IgnoreQueryFilters()
            .Where(k => k.TenantId == tenantId && !k.IsDeleted)
            .ToListAsync();

        var onlyLegit = Assert.Single(itemsAfterGitSync);
        Assert.Equal("legit.md", onlyLegit.FilePath);
        Assert.Equal("SAFE_LEGIT_CONTENT", onlyLegit.Content);
        Assert.DoesNotContain(itemsAfterGitSync, k => k.Content.Contains(outsideSecretMarker, StringComparison.Ordinal));
        Assert.DoesNotContain(itemsAfterGitSync, k => k.Content.Contains(outsideNestedMarker, StringComparison.Ordinal));
        Assert.DoesNotContain(itemsAfterGitSync, k => k.FilePath == "leak-file.md");

        // 4. Direct OS-level symlinks placed inside cloned working tree MUST ALSO be blocked by WalkFiles + read gate!
        var clonedDir = Path.Combine(Path.GetTempPath(), "knowz-git-sync", gitRepo.Id.ToString());
        Assert.True(Directory.Exists(clonedDir), "Expected cloned working tree to exist for OS-level symlink test.");
        var directFileSymlink = Path.Combine(clonedDir, "os-symlink.md");
        var directDirSymlink = Path.Combine(clonedDir, "os-escape-dir");
        if (!File.Exists(directFileSymlink)) File.CreateSymbolicLink(directFileSymlink, outsideFile);
        if (!Directory.Exists(directDirSymlink)) Directory.CreateSymbolicLink(directDirSymlink, outsideDir);

        var walked = GitSyncService.WalkFiles(clonedDir, ["**/*.md"]);
        Assert.Contains(walked, w => w.RelativePath == "legit.md");
        Assert.DoesNotContain(walked, w => w.RelativePath == "os-symlink.md");
        Assert.DoesNotContain(walked, w => w.RelativePath.Contains("os-escape-dir", StringComparison.Ordinal));
        Assert.DoesNotContain(walked, w => w.RelativePath.Contains("nested.md", StringComparison.Ordinal));
        Assert.False(GitSyncService.IsSafeContainedRegularFile(clonedDir, directFileSymlink));
        Assert.False(GitSyncService.IsSafeContainedRegularFile(clonedDir, Path.Combine(directDirSymlink, "nested.md")));
        Assert.True(GitSyncService.IsSafeContainedRegularFile(clonedDir, Path.Combine(clonedDir, "legit.md")));
    }

    // =========================================================================
    // Finding 2 (B4-R9-H2 HIGH): Archive Export & Import Bypass
    // =========================================================================

    [Fact]
    public async Task B4_R9_H2_ArchiveExportAndImport_EnforceActiveTenant_SandboxContainment_AndUnrestrictedAdmin()
    {
        var itemOnlyAId = Guid.NewGuid();
        var itemMultiABId = Guid.NewGuid();
        var itemUnvaultedId = Guid.NewGuid();

        using (var db = CreateDb(_tenantId, _adminUserId))
        {
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = itemOnlyAId, TenantId = _tenantId, Title = "Only A", Content = "Body A" },
                new Knowledge { Id = itemMultiABId, TenantId = _tenantId, Title = "Multi AB", Content = "Body AB" },
                new Knowledge { Id = itemUnvaultedId, TenantId = _tenantId, Title = "Unvaulted", Content = "Body U" });
            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = itemOnlyAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = itemMultiABId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = itemMultiABId, VaultId = _vaultBId, IsPrimary = false });
            await db.SaveChangesAsync();
        }

        // 1. Suspended / inactive tenant -> 403 across capabilities, identity, export, import plan
        using (var inactiveAdmin = CreateClient(_inactiveAdminCred))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.GetAsync("/api/v1/portability/capabilities")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.GetAsync("/api/v1/portability/archives/identity")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Tenant" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Vault", vaultIds = new[] { _inactiveVaultId } })).StatusCode);
        }

        // 2. Vault-restricted Admin (Vault A only, HasAllVaultsAccess = false) MUST NOT export Tenant or unvaulted items
        using (var restrictedAdmin = CreateClient(_restrictedAdminCred))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Tenant" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "SingleItem", knowledgeItemIds = new[] { itemUnvaultedId } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Vault", vaultIds = new[] { _vaultBId } })).StatusCode);

            // Positive control: restricted admin CAN export Vault A
            var okVaultA = await restrictedAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Vault", vaultIds = new[] { _vaultAId } });
            Assert.Equal(HttpStatusCode.OK, okVaultA.StatusCode);
        }

        // 3. Sandboxed Unrestricted Admin (pinned to Vault A) MUST NOT export Tenant, Vault B, Multi-Vault AB item, or unvaulted item
        using (var sandboxAdmin = CreateClient(_adminCred, sandboxVaultId: _vaultAId))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Tenant" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Vault", vaultIds = new[] { _vaultBId } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "SingleItem", knowledgeItemIds = new[] { itemMultiABId } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "SingleItem", knowledgeItemIds = new[] { itemUnvaultedId } })).StatusCode);

            // Positive control: sandboxed admin CAN export Vault A and single item solely in Vault A
            Assert.Equal(HttpStatusCode.OK, (await sandboxAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "Vault", vaultIds = new[] { _vaultAId } })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await sandboxAdmin.PostAsJsonAsync("/api/v1/portability/archives/export", new { scopeType = "SingleItem", knowledgeItemIds = new[] { itemOnlyAId } })).StatusCode);
        }

        // 4. Build a valid signed archive to test Import Plan & Commit authorization gates
        var (archiveBytes, sourceVaultId, signerFingerprint) = await CreateSignedOrdinaryArchiveAsync();

        HttpRequestMessage MakePlanRequest(string query, string idempotency)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/portability/imports/plan?{query}")
            {
                Content = new ByteArrayContent(archiveBytes)
            };
            req.Headers.Add("Idempotency-Key", idempotency);
            return req;
        }

        // 4a. Inactive tenant -> 403 on import plan
        using (var inactiveAdmin = CreateClient(_inactiveAdminCred))
        {
            using var req = MakePlanRequest($"expectedSignerFingerprint={signerFingerprint}", $"inact-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await inactiveAdmin.SendAsync(req)).StatusCode);
        }

        // 4b. Vault-restricted Admin -> 403 on tenant-wide import (no targetVaultId / vaultMappings)
        using (var restrictedAdmin = CreateClient(_restrictedAdminCred))
        {
            using var reqTenant = MakePlanRequest($"expectedSignerFingerprint={signerFingerprint}", $"radm-t-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.SendAsync(reqTenant)).StatusCode);

            // Positive control: restricted admin CAN plan import into Vault A (where they have CanWrite)
            using var reqVaultA = MakePlanRequest($"targetVaultId={_vaultAId:D}&expectedSignerFingerprint={signerFingerprint}", $"radm-va-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.OK, (await restrictedAdmin.SendAsync(reqVaultA)).StatusCode);
        }

        // 4c. Admin with HasAllVaultsAccess=true but CanCreateVaults=false -> 403 on tenant-wide import that creates vaults
        using (var noCreateAdmin = CreateClient(_noCreateAdminCred))
        {
            using var reqTenant = MakePlanRequest($"expectedSignerFingerprint={signerFingerprint}", $"ncadm-t-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await noCreateAdmin.SendAsync(reqTenant)).StatusCode);
        }

        // 4d. Sandboxed Admin (pinned to Vault A) -> 403 on tenant-wide, targetVaultId=VaultB, or vaultMappings->VaultB
        var mapToVaultB = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [sourceVaultId] = _vaultBId })));
        using (var sandboxAdmin = CreateClient(_adminCred, sandboxVaultId: _vaultAId))
        {
            using var reqTenant = MakePlanRequest($"expectedSignerFingerprint={signerFingerprint}", $"sb-t-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.SendAsync(reqTenant)).StatusCode);

            using var reqVaultB = MakePlanRequest($"targetVaultId={_vaultBId:D}&expectedSignerFingerprint={signerFingerprint}", $"sb-vb-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.SendAsync(reqVaultB)).StatusCode);

            using var reqMapB = MakePlanRequest($"vaultMappings={mapToVaultB}&expectedSignerFingerprint={signerFingerprint}", $"sb-mb-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.SendAsync(reqMapB)).StatusCode);

            // Positive control: sandboxed admin CAN plan + commit import into Vault A
            using var reqVaultA = MakePlanRequest($"targetVaultId={_vaultAId:D}&expectedSignerFingerprint={signerFingerprint}", $"sb-va-{Guid.NewGuid():N}");
            using var planResp = await sandboxAdmin.SendAsync(reqVaultA);
            Assert.Equal(HttpStatusCode.OK, planResp.StatusCode);
            var plan = await planResp.Content.ReadFromJsonAsync<ArchiveImportPlan>();
            Assert.NotNull(plan);
            using var commitResp = await sandboxAdmin.PostAsync($"/api/v1/portability/imports/{plan!.PlanId}/commit", null);
            Assert.Equal(HttpStatusCode.OK, commitResp.StatusCode);
        }

        // 4e. Plan created unsandboxed for Vault B CANNOT be committed while sandboxed to Vault A
        Guid vaultBPlanId;
        using (var unsandboxedAdmin = CreateClient(_adminCred))
        {
            using var reqVaultB = MakePlanRequest($"targetVaultId={_vaultBId:D}&expectedSignerFingerprint={signerFingerprint}", $"un-vb-{Guid.NewGuid():N}");
            using var resp = await unsandboxedAdmin.SendAsync(reqVaultB);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            vaultBPlanId = (await resp.Content.ReadFromJsonAsync<ArchiveImportPlan>())!.PlanId;
        }
        using (var sandboxAdmin = CreateClient(_adminCred, sandboxVaultId: _vaultAId))
        {
            using var commitResp = await sandboxAdmin.PostAsync($"/api/v1/portability/imports/{vaultBPlanId}/commit", null);
            Assert.Equal(HttpStatusCode.Forbidden, commitResp.StatusCode);
        }

        // 4f. Partial vaultMappings leaving an unmapped source vault MUST be rejected for sandboxed & restricted admins!
        var (twoVaultArchiveBytes, firstSourceVaultId, twoVaultSigner) = await CreateSignedTwoVaultArchiveAsync();
        var partialMapToA = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [firstSourceVaultId] = _vaultAId })));
        HttpRequestMessage MakeTwoVaultPlan(string idempotency)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/portability/imports/plan?vaultMappings={partialMapToA}&expectedSignerFingerprint={twoVaultSigner}")
            {
                Content = new ByteArrayContent(twoVaultArchiveBytes)
            };
            req.Headers.Add("Idempotency-Key", idempotency);
            return req;
        }
        using (var restrictedAdmin = CreateClient(_restrictedAdminCred))
        {
            using var req = MakeTwoVaultPlan($"radm-partial-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await restrictedAdmin.SendAsync(req)).StatusCode);
        }
        using (var sandboxAdmin = CreateClient(_adminCred, sandboxVaultId: _vaultAId))
        {
            using var req = MakeTwoVaultPlan($"sb-partial-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.SendAsync(req)).StatusCode);
        }
    }

    // =========================================================================
    // Finding 3 (B4-R9-H3 HIGH): Sync Platform Browse & Connection Management + SyncCallerVaultAccess
    // =========================================================================

    [Fact]
    public async Task B4_R9_H3_SyncPlatformBrowse_And_ConnectionManagement_DenyRegularUser_RestrictedAdmin_SandboxedAdmin_AndInactiveTenant()
    {
        var remoteVaultId = Guid.NewGuid();
        var remoteKnowledgeId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();

        var routes = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Get, "/api/v1/sync/platform/vaults", null),
            (HttpMethod.Get, $"/api/v1/sync/platform/vaults/{remoteVaultId}/knowledge", null),
            (HttpMethod.Get, $"/api/v1/sync/platform/knowledge/{remoteKnowledgeId}", null),
            (HttpMethod.Get, "/api/v1/sync/connection", null),
            (HttpMethod.Put, "/api/v1/sync/connection", new { platformApiUrl = "https://api.knowz.io", apiKey = $"kz_{Guid.NewGuid():N}" }),
            (HttpMethod.Delete, "/api/v1/sync/connection", null),
            (HttpMethod.Post, "/api/v1/sync/connection/test", null),
            (HttpMethod.Post, "/api/v1/sync/connection/test-candidate", new { platformApiUrl = "https://api.knowz.io", apiKey = $"kz_{Guid.NewGuid():N}" }),
            (HttpMethod.Get, "/api/v1/sync/connections", null),
            (HttpMethod.Post, "/api/v1/sync/connections", new { platformApiUrl = "https://api.knowz.io", apiKey = $"kz_{Guid.NewGuid():N}" }),
            (HttpMethod.Get, $"/api/v1/sync/connections/{connectionId}", null),
            (HttpMethod.Put, $"/api/v1/sync/connections/{connectionId}", new { platformApiUrl = "https://api.knowz.io", apiKey = $"kz_{Guid.NewGuid():N}" }),
            (HttpMethod.Delete, $"/api/v1/sync/connections/{connectionId}", null),
            (HttpMethod.Post, $"/api/v1/sync/connections/{connectionId}/test", null)
        };

        var unauthorizedCallers = new (string Label, Func<HttpClient> Create)[]
        {
            ("RegularUser", () => CreateClient(_regularUserCred)),
            ("RestrictedAdmin", () => CreateClient(_restrictedAdminCred)),
            ("SandboxedAdmin", () => CreateClient(_adminCred, sandboxVaultId: _vaultAId)),
            ("InactiveTenantAdmin", () => CreateClient(_inactiveAdminCred))
        };

        _mockPlatformClient.ClearReceivedCalls();
        _mockConnectionService.ClearReceivedCalls();

        foreach (var (label, create) in unauthorizedCallers)
        {
            using var client = create();
            foreach (var (method, path, body) in routes)
            {
                using var req = new HttpRequestMessage(method, path);
                if (body != null) req.Content = JsonContent.Create(body);
                using var resp = await client.SendAsync(req);
                Assert.True(resp.StatusCode == HttpStatusCode.Forbidden,
                    $"[{label}] {method} {path} must return 403 Forbidden, got {resp.StatusCode}");
            }
        }

        Assert.Empty(_mockPlatformClient.ReceivedCalls());
        Assert.Empty(_mockConnectionService.ReceivedCalls());

        // Positive control: active, unrestricted, non-sandboxed Admin succeeds on browse and connection routes
        using (var admin = CreateClient(_adminCred))
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/sync/platform/vaults")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/sync/connection")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/sync/connections")).StatusCode);
        }
    }

    [Fact]
    public async Task B4_R9_H3_SyncCallerVaultAccess_EnforcesSandbox_AndActiveTenant_AcrossAllVaultAndLinkChecks()
    {
        var tenantId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var vaultA = Guid.NewGuid();
        var vaultB = Guid.NewGuid();
        var sharedItemId = Guid.NewGuid();
        var linkA = Guid.NewGuid();
        var linkB = Guid.NewGuid();

        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);
        await using var db = new SelfHostedDbContext(
            new DbContextOptionsBuilder<SelfHostedDbContext>().UseInMemoryDatabase($"r9_sync_access_{Guid.NewGuid():N}").Options,
            tp, new TestActor(adminId));

        var tenant = new Tenant { Id = tenantId, Name = "Sync Active", Slug = "sync-active", IsActive = true };
        db.Tenants.Add(tenant);
        db.Users.Add(new User { Id = adminId, TenantId = tenantId, Username = "sync-adm", Role = UserRole.Admin, IsActive = true });
        db.UserTenantMemberships.Add(new UserTenantMembership { TenantId = tenantId, UserId = adminId, Role = UserRole.Admin, IsActive = true });
        db.UserPermissions.Add(new UserPermissions { TenantId = tenantId, UserId = adminId, HasAllVaultsAccess = true, CanCreateVaults = true });
        db.Vaults.AddRange(
            new Vault { Id = vaultA, TenantId = tenantId, Name = "VA" },
            new Vault { Id = vaultB, TenantId = tenantId, Name = "VB" });
        db.VaultSyncLinks.AddRange(
            new VaultSyncLink { Id = linkA, LocalVaultId = vaultA, RemoteVaultId = Guid.NewGuid() },
            new VaultSyncLink { Id = linkB, LocalVaultId = vaultB, RemoteVaultId = Guid.NewGuid() });
        db.KnowledgeItems.Add(new Knowledge { Id = sharedItemId, TenantId = tenantId, Title = "Shared", Content = "Body" });
        db.KnowledgeVaults.AddRange(
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = sharedItemId, VaultId = vaultA, IsPrimary = true },
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = sharedItemId, VaultId = vaultB, IsPrimary = false });
        await db.SaveChangesAsync();

        var sandboxServices = new ServiceCollection();
        sandboxServices.AddSingleton<IMcpSandboxContext>(new McpSandboxContext { SandboxVaultId = vaultA });
        await using var spSandboxed = sandboxServices.BuildServiceProvider();

        var unsandboxedServices = new ServiceCollection();
        unsandboxedServices.AddSingleton<IMcpSandboxContext>(new McpSandboxContext { SandboxVaultId = null });
        await using var spUnsandboxed = unsandboxedServices.BuildServiceProvider();

        HttpContext BuildContext(IServiceProvider sp) => new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, adminId.ToString("D")),
                new Claim(ClaimTypes.Role, "Admin"),
                new Claim("tenantId", tenantId.ToString("D"))
            ], "unit"))
        };

        var policy = new SyncCallerVaultAccess(db, tp, new VaultAccessService(db));
        var sandboxedCtx = BuildContext(spSandboxed);
        var unsandboxedCtx = BuildContext(spUnsandboxed);

        // Sandboxed to Vault A: strictly pinned to Vault A
        var readable = await policy.ReadableVaultsAsync(sandboxedCtx, CancellationToken.None);
        Assert.NotNull(readable);
        Assert.Equal([vaultA], readable);

        Assert.True(await policy.CanRunAsync(sandboxedCtx, vaultA, SyncDirection.Full, CancellationToken.None));
        Assert.False(await policy.CanRunAsync(sandboxedCtx, vaultB, SyncDirection.PushOnly, CancellationToken.None));
        Assert.False(await policy.CanRunAsync(sandboxedCtx, vaultB, SyncDirection.Full, CancellationToken.None));
        Assert.True(await policy.CanManageAsync(sandboxedCtx, vaultA, CancellationToken.None));
        Assert.False(await policy.CanManageAsync(sandboxedCtx, vaultB, CancellationToken.None));
        Assert.True(await policy.CanRunLinkAsync(sandboxedCtx, linkA, SyncDirection.PullOnly, CancellationToken.None));
        Assert.False(await policy.CanRunLinkAsync(sandboxedCtx, linkB, SyncDirection.PushOnly, CancellationToken.None));
        // Pulling an existing item co-located in Vault A + Vault B while sandboxed to Vault A MUST be denied!
        Assert.False(await policy.CanRunLinkAsync(sandboxedCtx, linkA, SyncDirection.PullOnly, CancellationToken.None, sharedItemId));
        // Sandboxed caller MUST NOT read tenant-wide audit rows
        Assert.False(await policy.CanReadTenantAuditAsync(sandboxedCtx, adminId, CancellationToken.None));

        // Positive control: unsandboxed active admin can access both vaults and tenant audit
        Assert.True(await policy.CanRunAsync(unsandboxedCtx, vaultB, SyncDirection.Full, CancellationToken.None));
        Assert.True(await policy.CanReadTenantAuditAsync(unsandboxedCtx, adminId, CancellationToken.None));

        // Suspended tenant: ALL checks fail closed even when unsandboxed
        tenant.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Null(await policy.ReadableVaultsAsync(unsandboxedCtx, CancellationToken.None));
        Assert.False(await policy.CanRunAsync(unsandboxedCtx, vaultA, SyncDirection.PushOnly, CancellationToken.None));
        Assert.False(await policy.CanManageAsync(unsandboxedCtx, vaultA, CancellationToken.None));
        Assert.False(await policy.CanRunLinkAsync(unsandboxedCtx, linkA, SyncDirection.PushOnly, CancellationToken.None));
        Assert.False(await policy.CanReadTenantAuditAsync(unsandboxedCtx, adminId, CancellationToken.None));
    }

    // =========================================================================
    // Finding 4 (B4-R9-H4 HIGH): Encrypted Vault/Graph/File/Attachment Multi-Vault & Sandbox
    // =========================================================================

    [Fact]
    public async Task B4_R9_H4_EncryptedEndpoints_EnforceMcpSandbox_AndRequireAllOwningVaultsOnEveryWrite()
    {
        var tenantId = Guid.NewGuid();
        var storageDir = Path.Combine(_directory, $"enc_r9_{Guid.NewGuid():N}");
        Directory.CreateDirectory(storageDir);
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        await using var db = new SelfHostedDbContext(
            new DbContextOptionsBuilder<SelfHostedDbContext>()
                .UseInMemoryDatabase($"r9_enc_{Guid.NewGuid():N}")
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options,
            tp);

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Enc Active", Slug = "enc-active", IsActive = true });
        await db.SaveChangesAsync();

        var storage = new LocalFileStorageProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:Local:RootPath"] = storageDir }).Build(),
            NullLogger<LocalFileStorageProvider>.Instance);
        var graph = new SelfHostedGraphStore(
            db, tp,
            new PortableImportService(db, tp, storage, NullLogger<PortableImportService>.Instance),
            new PortableExportService(db, tp, storage, Options.Create(new SelfHostedOptions()), NullLogger<PortableExportService>.Instance),
            storage);
        var lifecycle = new SelfHostedSealedStore(db, tp, NullLogger<SelfHostedSealedStore>.Instance);
        var sealedFiles = new SelfHostedSealedFiles(db, tp, lifecycle, storage);

        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        jsonOpts.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        var fixtureJson = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "portable-graph-v1.json"));
        var source = JsonSerializer.Deserialize<PortableExportPackage>(fixtureJson, jsonOpts)!;

        // Import fixture into Vault A (creates sealed item, comment, version, file, attachment, crypto context)
        Assert.True((await graph.ImportAsync(source, null, "trusted:r9-enc", ImportConflictStrategy.Skip, null, CancellationToken.None)).Success);

        var vaultA = await db.Vaults.SingleAsync();
        var vaultB = new Vault { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Vault B" };
        db.Vaults.Add(vaultB);

        var sealedItem = await db.ShSealedKnowledge.AsNoTracking().SingleAsync();
        var sealedComment = await db.ShSealedComments.AsNoTracking().FirstAsync();
        var sealedFile = await db.ShSealedFiles.AsNoTracking().SingleAsync();
        var sealedAttachment = await db.ShSealedAttachments.AsNoTracking().FirstAsync(a => a.KnowledgeId == sealedItem.KnowledgeId);
        var sealedVersion = await db.ShSealedVersions.AsNoTracking().FirstAsync();

        // Co-locate the sealed item in BOTH Vault A and Vault B!
        db.KnowledgeVaults.Add(new KnowledgeVault { TenantId = tenantId, KnowledgeId = sealedItem.KnowledgeId, VaultId = vaultB.Id, IsPrimary = false });

        // Select primary write context for Vault A so edits would otherwise succeed
        var catalogA = (await lifecycle.GetCatalogAsync(vaultA.Id, CancellationToken.None))!;
        var keyA = catalogA.Keys.First();
        Assert.True((await lifecycle.SelectPrimaryAsync(vaultA.Id, keyA.ContextId, keyA.Fingerprint, catalogA.Revision, CancellationToken.None, keyA.Generation)).Ok);

        // Two callers:
        // 1. vaultAOnlyWriter: write access to Vault A ONLY (NO access to Vault B)
        // 2. fullAdmin: unrestricted Admin (will be tested both unsandboxed and sandboxed to Vault A)
        var vaultAOnlyWriter = new User { Id = Guid.NewGuid(), TenantId = tenantId, Username = "va-only", Role = UserRole.User, IsActive = true };
        var fullAdmin = new User { Id = Guid.NewGuid(), TenantId = tenantId, Username = "full-admin", Role = UserRole.Admin, IsActive = true };
        db.Users.AddRange(vaultAOnlyWriter, fullAdmin);
        db.UserPermissions.AddRange(
            new UserPermissions { TenantId = tenantId, UserId = vaultAOnlyWriter.Id, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { TenantId = tenantId, UserId = fullAdmin.Id, HasAllVaultsAccess = true, CanCreateVaults = true });
        db.UserVaultAccess.Add(new UserVaultAccess
        {
            TenantId = tenantId, UserId = vaultAOnlyWriter.Id, VaultId = vaultA.Id,
            CanRead = true, CanWrite = true, CanDelete = true
        });
        await db.SaveChangesAsync();

        // Build test HTTP host with swappable caller + sandbox headers
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(lifecycle);
        builder.Services.AddSingleton(graph);
        builder.Services.AddSingleton(sealedFiles);
        builder.Services.AddSingleton<IVaultAccessService>(new VaultAccessService(db));
        builder.Services.AddScoped<IMcpSandboxContext, McpSandboxContext>();

        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            var uid = http.Request.Headers["X-Test-User"].FirstOrDefault() ?? fullAdmin.Id.ToString("D");
            var role = http.Request.Headers["X-Test-Role"].FirstOrDefault() ?? "Admin";
            if (Guid.TryParse(http.Request.Headers["X-Test-Sandbox"].FirstOrDefault(), out var sb))
            {
                http.RequestServices.GetRequiredService<IMcpSandboxContext>().SandboxVaultId = sb;
            }
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, uid),
                new Claim("tenantId", tenantId.ToString("D")),
                new Claim(ClaimTypes.Role, role)
            ], "synthetic"));
            await next();
        });
        app.MapEncryptedVaultEndpoints();
        await app.StartAsync();

        HttpClient ClientFor(Guid userId, string role, Guid? sandboxVaultId = null)
        {
            var c = app.GetTestClient();
            c.DefaultRequestHeaders.Add("X-Test-User", userId.ToString("D"));
            c.DefaultRequestHeaders.Add("X-Test-Role", role);
            if (sandboxVaultId.HasValue)
                c.DefaultRequestHeaders.Add("X-Test-Sandbox", sandboxVaultId.Value.ToString("D"));
            return c;
        }

        // Fetch valid revisions/payloads as unsandboxed fullAdmin first
        using var fullAdminClient = ClientFor(fullAdmin.Id, "Admin");
        var itemPayload = await fullAdminClient.GetFromJsonAsync<JsonElement>($"/api/v1/vaults/{vaultA.Id}/encryption/payloads/knowledge/{sealedItem.KnowledgeId}");
        var commentPayload = await fullAdminClient.GetFromJsonAsync<JsonElement>($"/api/v1/vaults/{vaultA.Id}/encryption/payloads/comment/{sealedComment.Id}");
        var filePayload = await fullAdminClient.GetFromJsonAsync<JsonElement>($"/api/v1/vaults/{vaultA.Id}/encryption/payloads/file/{sealedFile.Id}");
        var attachPayload = await fullAdminClient.GetFromJsonAsync<JsonElement>($"/api/v1/vaults/{vaultA.Id}/encryption/payloads/attachment/{sealedAttachment.Id}");

        // --- A. Vault-A-only writer MUST BE DENIED (403) on ALL mutating endpoints for multi-vault (Vault A + Vault B) sealed graph ---
        using (var vaWriter = ClientFor(vaultAOnlyWriter.Id, "User"))
        {
            // GET read still permitted (.Any) because writer can read Vault A
            Assert.Equal(HttpStatusCode.OK, (await vaWriter.GetAsync($"/api/v1/encrypted/items/{sealedItem.KnowledgeId}")).StatusCode);

            // PUT /api/v1/encrypted/items/{id} -> 403
            using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/items/{sealedItem.KnowledgeId}")
            {
                Content = JsonContent.Create(new { vaultId = vaultA.Id, record = itemPayload.GetProperty("record"), payloadKeyReferences = itemPayload.GetProperty("payloadKeyReferences") })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", itemPayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await vaWriter.SendAsync(req)).StatusCode);
            }

            // POST /api/v1/encrypted/items/{id}/local-unlock -> 403
            Assert.Equal(HttpStatusCode.Forbidden, (await vaWriter.PostAsJsonAsync(
                $"/api/v1/encrypted/items/{sealedItem.KnowledgeId}/local-unlock",
                new { verified = true, fingerprint = keyA.Fingerprint })).StatusCode);

            // POST /api/v1/encrypted/items/{knowledgeId}/comments -> 403
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/encrypted/items/{sealedItem.KnowledgeId}/comments")
            {
                Content = JsonContent.Create(new { vaultId = vaultA.Id, record = commentPayload.GetProperty("record"), payloadKeyReferences = commentPayload.GetProperty("payloadKeyReferences") })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", itemPayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await vaWriter.SendAsync(req)).StatusCode);
            }

            // PUT /api/v1/encrypted/comments/{commentId} -> 403
            using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/comments/{sealedComment.Id}")
            {
                Content = JsonContent.Create(new { vaultId = vaultA.Id, record = commentPayload.GetProperty("record"), payloadKeyReferences = commentPayload.GetProperty("payloadKeyReferences") })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", commentPayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await vaWriter.SendAsync(req)).StatusCode);
            }

            // POST /api/v1/encrypted/items/{id}/versions/{versionId}/restore -> 403
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/encrypted/items/{sealedItem.KnowledgeId}/versions/{sealedVersion.Id}/restore"))
            {
                req.Headers.TryAddWithoutValidation("If-Match", itemPayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await vaWriter.SendAsync(req)).StatusCode);
            }

            // PUT /api/v1/encrypted/files/{fileId} -> 403
            using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/files/{sealedFile.Id}")
            {
                Content = JsonContent.Create(new
                {
                    vaultId = vaultA.Id,
                    record = filePayload.GetProperty("record"),
                    payloadKeyReferences = filePayload.GetProperty("payloadKeyReferences"),
                    attachments = Array.Empty<object>()
                })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", filePayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await vaWriter.SendAsync(req)).StatusCode);
            }

            // PUT /api/v1/encrypted/attachments/{id} -> 403
            using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/attachments/{sealedAttachment.Id}")
            {
                Content = JsonContent.Create(new
                {
                    vaultId = vaultA.Id,
                    record = attachPayload.GetProperty("record"),
                    payloadKeyReferences = attachPayload.GetProperty("payloadKeyReferences")
                })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", attachPayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await vaWriter.SendAsync(req)).StatusCode);
            }
        }

        // --- B. Sandboxed Admin (pinned to Vault A) MUST BE DENIED (403) on Vault B graph endpoints AND multi-vault AB writes ---
        using (var sbAdmin = ClientFor(fullAdmin.Id, "Admin", sandboxVaultId: vaultA.Id))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.GetAsync($"/api/v1/vaults/{vaultB.Id}/encryption")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.GetAsync($"/api/v1/vaults/{vaultB.Id}/encryption/write-admission")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.GetAsync($"/api/v1/vaults/{vaultB.Id}/encryption/contexts")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.PutAsJsonAsync($"/api/v1/vaults/{vaultB.Id}/encryption/primary-context",
                new { contextId = keyA.ContextId, fingerprint = keyA.Fingerprint, expectedRevision = catalogA.Revision })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.GetAsync($"/api/v1/vaults/{vaultB.Id}/encryption/payloads/knowledge/{sealedItem.KnowledgeId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.GetAsync($"/api/v1/vaults/{vaultB.Id}/encryption/files/{sealedFile.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.GetAsync($"/api/v1/encrypted/vaults/{vaultB.Id}/export")).StatusCode);

            // Multi-vault (Vault A + Vault B) mutations MUST be rejected while sandboxed to Vault A
            using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/items/{sealedItem.KnowledgeId}")
            {
                Content = JsonContent.Create(new { vaultId = vaultA.Id, record = itemPayload.GetProperty("record"), payloadKeyReferences = itemPayload.GetProperty("payloadKeyReferences") })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", itemPayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.SendAsync(req)).StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/files/{sealedFile.Id}")
            {
                Content = JsonContent.Create(new
                {
                    vaultId = vaultA.Id,
                    record = filePayload.GetProperty("record"),
                    payloadKeyReferences = filePayload.GetProperty("payloadKeyReferences"),
                    attachments = Array.Empty<object>()
                })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", filePayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.SendAsync(req)).StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/attachments/{sealedAttachment.Id}")
            {
                Content = JsonContent.Create(new
                {
                    vaultId = vaultA.Id,
                    record = attachPayload.GetProperty("record"),
                    payloadKeyReferences = attachPayload.GetProperty("payloadKeyReferences")
                })
            })
            {
                req.Headers.TryAddWithoutValidation("If-Match", attachPayload.GetProperty("revision").GetString());
                Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.SendAsync(req)).StatusCode);
            }

            // Positive control: sandboxed Admin CAN read Vault A encryption status & contexts
            Assert.Equal(HttpStatusCode.OK, (await sbAdmin.GetAsync($"/api/v1/vaults/{vaultA.Id}/encryption")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await sbAdmin.GetAsync($"/api/v1/vaults/{vaultA.Id}/encryption/contexts")).StatusCode);
        }

        // --- C. Positive control: Unsandboxed fullAdmin CAN update the multi-vault sealed item and attachment ---
        using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/items/{sealedItem.KnowledgeId}")
        {
            Content = JsonContent.Create(new { vaultId = vaultA.Id, record = itemPayload.GetProperty("record"), payloadKeyReferences = itemPayload.GetProperty("payloadKeyReferences") })
        })
        {
            req.Headers.TryAddWithoutValidation("If-Match", itemPayload.GetProperty("revision").GetString());
            Assert.Equal(HttpStatusCode.OK, (await fullAdminClient.SendAsync(req)).StatusCode);
        }
        using (var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/encrypted/attachments/{sealedAttachment.Id}")
        {
            Content = JsonContent.Create(new { vaultId = vaultA.Id, record = attachPayload.GetProperty("record"), payloadKeyReferences = attachPayload.GetProperty("payloadKeyReferences") })
        })
        {
            req.Headers.TryAddWithoutValidation("If-Match", attachPayload.GetProperty("revision").GetString());
            Assert.Equal(HttpStatusCode.OK, (await fullAdminClient.SendAsync(req)).StatusCode);
        }
    }

    // =========================================================================
    // Finding 5 (B4-R9-H5 HIGH): VaultScopedExportService Custody, Soft-Delete, Moderation, Commit Targets
    // =========================================================================

    [Fact]
    public async Task B4_R9_H5_VaultScopedExportService_ExcludesProtectedItems_HiddenOrDeletedComments_ProtectedFiles_AndInvalidCommitTargets()
    {
        var tenantId = Guid.NewGuid();
        var vaultA = Guid.NewGuid();
        var vaultB = Guid.NewGuid();
        var vaultProtected = Guid.NewGuid();
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        await using var db = new SelfHostedDbContext(
            new DbContextOptionsBuilder<SelfHostedDbContext>().UseInMemoryDatabase($"r9_export_{Guid.NewGuid():N}").Options,
            tp, new TestActor(Guid.NewGuid()));

        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Export Active", Slug = "export-active", IsActive = true });
        db.Vaults.AddRange(
            new Vault { Id = vaultA, TenantId = tenantId, Name = "Ordinary A" },
            new Vault { Id = vaultB, TenantId = tenantId, Name = "Ordinary B" },
            new Vault { Id = vaultProtected, TenantId = tenantId, Name = "Protected P" });
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DestinationVaultId = vaultProtected,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });

        var ordinaryItem = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Ordinary", Content = "Safe Body" };
        var coProtectedItem = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "CoProtected", Content = "Leak CoProt" };
        var encFieldsItem = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "EncFields", Content = "Leak Enc", EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}" };
        var recoveringItem = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Recovering", Content = "Leak Rec", PortableRecoveryState = "suspended-release" };
        var keyRefItem = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "KeyRef", Content = "Leak KR" };

        var commitItem = new Knowledge
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Title = "Commit abc", Content = "Commit",
            Type = KnowledgeType.Commit, Source = "https://git.example.com/org/repo.git:main:commit:abc1234"
        };
        var targetOkFile = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "ok.cs", Content = "code", FilePath = "src/ok.cs" };
        var targetDeletedFile = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "del.cs", Content = "code", FilePath = "src/deleted.cs", IsDeleted = true };
        var targetOtherVaultFile = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "other.cs", Content = "code", FilePath = "src/other-vault.cs" };
        var targetEncFile = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "enc.cs", Content = "code", FilePath = "src/encrypted.cs", EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}" };
        var targetCoProtFile = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "coprot.cs", Content = "code", FilePath = "src/coprotected.cs" };

        // Comments on ordinaryItem
        var commentApproved = new KnowledgeComment { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = ordinaryItem.Id, Body = "Approved comment", PlatformData = "{\"moderationStatus\":\"Approved\"}" };
        var commentLegacy = new KnowledgeComment { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = ordinaryItem.Id, Body = "Legacy comment", PlatformData = null };
        var commentDeleted = new KnowledgeComment { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = ordinaryItem.Id, Body = "Deleted comment", IsDeleted = true };
        var commentPending = new KnowledgeComment { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = ordinaryItem.Id, Body = "Pending comment", PlatformData = "{\"moderationStatus\":\"Pending\"}" };
        var commentHidden = new KnowledgeComment { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = ordinaryItem.Id, Body = "Hidden comment", PlatformData = "{\"moderationStatus\":\"Hidden\"}" };
        var commentKeyRef = new KnowledgeComment { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = ordinaryItem.Id, Body = "KeyRef comment" };
        var commentSealed = new KnowledgeComment { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = ordinaryItem.Id, Body = "Sealed shadow comment" };

        // FileRecords attached to ordinaryItem
        var fileOk = new FileRecord { Id = Guid.NewGuid(), TenantId = tenantId, FileName = "ok.txt", ContentType = "text/plain", SizeBytes = 10 };
        var fileDeleted = new FileRecord { Id = Guid.NewGuid(), TenantId = tenantId, FileName = "deleted.txt", ContentType = "text/plain", SizeBytes = 10, IsDeleted = true };
        var fileEncFields = new FileRecord { Id = Guid.NewGuid(), TenantId = tenantId, FileName = "enc.txt", ContentType = "text/plain", SizeBytes = 10, EncryptedFieldsJson = "{\"fields\":{\"fileName\":\"c\"}}" };
        var fileSealed = new FileRecord { Id = Guid.NewGuid(), TenantId = tenantId, FileName = "sealed.txt", ContentType = "text/plain", SizeBytes = 10 };
        var fileKeyRef = new FileRecord { Id = Guid.NewGuid(), TenantId = tenantId, FileName = "keyref.txt", ContentType = "text/plain", SizeBytes = 10 };
        var fileSealedAttachment = new FileRecord { Id = Guid.NewGuid(), TenantId = tenantId, FileName = "sealed-att.txt", ContentType = "text/plain", SizeBytes = 10 };

        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(
                ordinaryItem, coProtectedItem, encFieldsItem, recoveringItem, keyRefItem,
                commitItem, targetOkFile, targetDeletedFile, targetOtherVaultFile, targetEncFile, targetCoProtFile);

            // Note: keep recoveringItem in vaultProtected (and co-located in vaultA) so vaultA itself stays ordinary
            // while coProtectedItem and recoveringItem are co-located in vaultProtected!
            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = ordinaryItem.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = coProtectedItem.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = coProtectedItem.Id, VaultId = vaultProtected, IsPrimary = false },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = encFieldsItem.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = keyRefItem.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitItem.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = targetOkFile.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = targetDeletedFile.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = targetOtherVaultFile.Id, VaultId = vaultB, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = targetEncFile.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = targetCoProtFile.Id, VaultId = vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = targetCoProtFile.Id, VaultId = vaultProtected, IsPrimary = false });

            db.Comments.AddRange(commentApproved, commentLegacy, commentDeleted, commentPending, commentHidden, commentKeyRef, commentSealed);
            db.ShSealedComments.Add(new ShSealedComment
            {
                Id = commentSealed.Id, TenantId = tenantId, KnowledgeId = ordinaryItem.Id,
                OriginalCommentId = commentSealed.Id, OriginalKnowledgeId = ordinaryItem.Id, Ciphertext = "cipher"
            });

            db.FileRecords.AddRange(fileOk, fileDeleted, fileEncFields, fileSealed, fileKeyRef, fileSealedAttachment);
            foreach (var f in new[] { fileOk, fileDeleted, fileEncFields, fileSealed, fileKeyRef, fileSealedAttachment })
            {
                db.FileAttachments.Add(new FileAttachment { TenantId = tenantId, FileRecordId = f.Id, KnowledgeId = ordinaryItem.Id });
            }
            db.ShSealedFiles.Add(new ShSealedFile { Id = fileSealed.Id, TenantId = tenantId, OriginalFileId = fileSealed.Id, VaultId = vaultProtected });
            db.ShSealedAttachments.Add(new ShSealedAttachment { Id = Guid.NewGuid(), TenantId = tenantId, FileRecordId = fileSealedAttachment.Id, KnowledgeId = ordinaryItem.Id });

            db.ShPayloadKeyReferences.AddRange(
                new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = tenantId, OwnerKind = "knowledge", OwnerId = keyRefItem.Id, Role = "body", ContextId = Guid.NewGuid() },
                new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = tenantId, OwnerKind = "comment", OwnerId = commentKeyRef.Id, Role = "field", FieldName = "body", ContextId = Guid.NewGuid() },
                new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = tenantId, OwnerKind = "file", OwnerId = fileKeyRef.Id, Role = "field", FieldName = "fileName", ContextId = Guid.NewGuid() });

            foreach (var target in new[] { targetOkFile, targetDeletedFile, targetOtherVaultFile, targetEncFile, targetCoProtFile })
            {
                db.KnowledgeRelationships.Add(new KnowledgeRelationship
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    SourceKnowledgeId = commitItem.Id,
                    TargetKnowledgeId = target.Id,
                    RelationshipType = KnowledgeRelationshipType.References
                });
            }

            await db.SaveChangesAsync();
        }

        var exporter = new VaultScopedExportService(db, tp, NullLogger<VaultScopedExportService>.Instance);

        // 1. ExportDeltaAsync on ordinary Vault A
        var delta = await exporter.ExportDeltaAsync(vaultA, since: null, syncLink: null, CancellationToken.None);

        var exportedKnowledgeIds = delta.Data.KnowledgeItems.Select(k => k.Id).ToHashSet();
        Assert.Contains(ordinaryItem.Id, exportedKnowledgeIds);
        Assert.Contains(commitItem.Id, exportedKnowledgeIds);
        Assert.Contains(targetOkFile.Id, exportedKnowledgeIds);
        Assert.DoesNotContain(coProtectedItem.Id, exportedKnowledgeIds);
        Assert.DoesNotContain(encFieldsItem.Id, exportedKnowledgeIds);
        Assert.DoesNotContain(keyRefItem.Id, exportedKnowledgeIds);
        Assert.DoesNotContain(targetEncFile.Id, exportedKnowledgeIds);
        Assert.DoesNotContain(targetCoProtFile.Id, exportedKnowledgeIds);

        // Comments: ONLY Approved and Legacy exported
        var exportedCommentIds = delta.Data.Comments.Select(c => c.Id).ToHashSet();
        Assert.Equal([commentApproved.Id, commentLegacy.Id], exportedCommentIds);

        // Files: ONLY ordinary live fileOk exported
        var exportedFileIds = delta.Data.FileRecords.Select(f => f.Id).ToHashSet();
        Assert.Equal([fileOk.Id], exportedFileIds);

        // Commit relationships: ONLY src/ok.cs exported
        var exportedCommit = delta.Data.KnowledgeItems.Single(k => k.Id == commitItem.Id);
        var onlyRel = Assert.Single(exportedCommit.Relationships!);
        Assert.Equal("src/ok.cs", onlyRel.TargetFilePath);

        // 2. ExportSingleItemAsync MUST reject protected/co-protected/encrypted/key-ref items with 409
        foreach (var blockedId in new[] { coProtectedItem.Id, encFieldsItem.Id, keyRefItem.Id })
        {
            var ex = await Assert.ThrowsAsync<ArchiveOperationException>(() =>
                exporter.ExportSingleItemAsync(vaultA, blockedId, CancellationToken.None));
            Assert.Equal(409, ex.StatusCode);
        }

        // 3. ExportSingleItemAsync on ordinaryItem MUST filter comments
        var singleOrd = await exporter.ExportSingleItemAsync(vaultA, ordinaryItem.Id, CancellationToken.None);
        Assert.Equal([commentApproved.Id, commentLegacy.Id], singleOrd.Data.Comments.Select(c => c.Id).ToHashSet());

        // 4. ExportSingleItemAsync on commitItem MUST filter commit target relationships
        var singleCommit = await exporter.ExportSingleItemAsync(vaultA, commitItem.Id, CancellationToken.None);
        var singleCommitRel = Assert.Single(singleCommit.Data.KnowledgeItems.Single().Relationships!);
        Assert.Equal("src/ok.cs", singleCommitRel.TargetFilePath);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static async Task<(byte[] Bytes, Guid SourceVaultId, string SignerFingerprint)> CreateSignedOrdinaryArchiveAsync()
    {
        var sourceTenantId = Guid.NewGuid();
        var sourceVaultId = Guid.NewGuid();
        var sourceItemId = Guid.NewGuid();
        var package = new PortableExportPackage
        {
            SchemaVersion = EncryptedGraphProfile.SchemaVersion,
            RequiredCapabilities = [EncryptedGraphProfile.Capability],
            SourceEdition = "selfhosted",
            SourceTenantId = sourceTenantId,
            ExportedAt = DateTime.UtcNow,
            Metadata = new PortableExportMetadata { TotalVaults = 1, TotalKnowledgeItems = 1 },
            Data = new PortableExportData
            {
                Vaults = [new PortableVault { Id = sourceVaultId, Name = "Source Vault", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow }],
                KnowledgeItems =
                [
                    new PortableKnowledge
                    {
                        Id = sourceItemId,
                        Title = "Imported Note",
                        Content = "Imported Body",
                        VaultIds = [sourceVaultId],
                        PrimaryVaultId = sourceVaultId,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    }
                ]
            }
        };

        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stream = new MemoryStream();
        var receipt = await KnowzArchiveWriter.WriteAsync(stream, [package], null, new()
        {
            SigningKey = signer,
            SourceSnapshot = $"r9-snapshot-{Guid.NewGuid():N}"
        });
        return (stream.ToArray(), sourceVaultId, receipt.SignerFingerprint);
    }

    private static async Task<(byte[] Bytes, Guid FirstSourceVaultId, string SignerFingerprint)> CreateSignedTwoVaultArchiveAsync()
    {
        var sourceTenantId = Guid.NewGuid();
        var vault1 = Guid.NewGuid();
        var vault2 = Guid.NewGuid();
        var package = new PortableExportPackage
        {
            SchemaVersion = EncryptedGraphProfile.SchemaVersion,
            RequiredCapabilities = [EncryptedGraphProfile.Capability],
            SourceEdition = "selfhosted",
            SourceTenantId = sourceTenantId,
            ExportedAt = DateTime.UtcNow,
            Metadata = new PortableExportMetadata { TotalVaults = 2, TotalKnowledgeItems = 1 },
            Data = new PortableExportData
            {
                Vaults =
                [
                    new PortableVault { Id = vault1, Name = "Source Vault 1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
                    new PortableVault { Id = vault2, Name = "Source Vault 2", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow }
                ],
                KnowledgeItems =
                [
                    new PortableKnowledge
                    {
                        Id = Guid.NewGuid(),
                        Title = "Item in Vault 2",
                        Content = "Body",
                        VaultIds = [vault2],
                        PrimaryVaultId = vault2,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    }
                ]
            }
        };

        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stream = new MemoryStream();
        var receipt = await KnowzArchiveWriter.WriteAsync(stream, [package], null, new()
        {
            SigningKey = signer,
            SourceSnapshot = $"r9-twovault-{Guid.NewGuid():N}"
        });
        return (stream.ToArray(), vault1, receipt.SignerFingerprint);
    }

    private sealed class TestActor(Guid id) : IPortableActorProvider
    {
        public Guid? ActorId => id;
    }

    private sealed class ContextFactory(DbContextOptions<SelfHostedDbContext> options, ITenantProvider tenantProvider)
        : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider);
    }
}
