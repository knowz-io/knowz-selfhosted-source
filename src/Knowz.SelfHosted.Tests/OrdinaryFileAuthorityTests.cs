using System.Net;
using System.Net.Http.Json;
using System.Text;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using NSubstitute;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Knowz.SelfHosted.Infrastructure.Services;

namespace Knowz.SelfHosted.Tests;

public sealed class OrdinaryFileAuthorityTests : IDisposable
{
    private readonly WebApplicationFactory<Program> factory;
    private readonly BulkAttachmentFault fault = new();
    private readonly IOpenAIService ai = Substitute.For<IOpenAIService>();
    private readonly ISearchService search = Substitute.For<ISearchService>();
    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid person = Guid.NewGuid();
    private readonly Guid sharedVault = Guid.NewGuid();
    private readonly Guid privateVault = Guid.NewGuid();
    private readonly Guid sharedKnowledge = Guid.NewGuid();
    private readonly Guid privateKnowledge = Guid.NewGuid();
    private readonly Guid sharedFile = Guid.NewGuid();
    private readonly Guid mixedFile = Guid.NewGuid();
    private readonly Guid orphan = Guid.NewGuid();
    private readonly Guid comment = Guid.NewGuid();
    private readonly DbContextOptions<SelfHostedDbContext> options;
    private readonly string? postgres = Environment.GetEnvironmentVariable("KNOWZ_TEST_FILE_AUTHORITY_POSTGRES");
    private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public OrdinaryFileAuthorityTests()
    {
        var database = $"file_authority_{Guid.NewGuid():N}";
        var optionsBuilder = new DbContextOptionsBuilder<SelfHostedDbContext>().AddInterceptors(fault);
        if (string.IsNullOrEmpty(postgres)) optionsBuilder.UseInMemoryDatabase(database);
        else
        {
            var connection = new NpgsqlConnectionStringBuilder(postgres);
            Assert.Equal("127.0.0.1", connection.Host);
            Assert.Equal(18473, connection.Port);
            connection.Database = database;
            connection.Pooling = false;
            optionsBuilder.UseNpgsql(connection.ConnectionString);
        }
        options = optionsBuilder.Options;
        if (postgres != null)
        {
            using var migrations = new SelfHostedDbContext(options, new FixtureTenant(tenant));
            migrations.Database.Migrate();
        }
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", "legacy-file-test");
            builder.UseSetting("SelfHosted:JwtSecret", "synthetic-in-process-test-only-32-characters");
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", directory);
            builder.ConfigureServices(services =>
            {
                var background = services.SingleOrDefault(d => d.ImplementationType == typeof(EnrichmentBackgroundService));
                if (background != null) services.Remove(background);
                services.RemoveAll<IOpenAIService>();
                services.AddSingleton(ai);
                services.RemoveAll<ISearchService>();
                services.AddSingleton(search);
                services.RemoveAll<DbContextOptions<SelfHostedDbContext>>();
                services.RemoveAll<DbContextOptions>();
                services.RemoveAll<SelfHostedDbContext>();
                services.RemoveAll<IDbContextFactory<SelfHostedDbContext>>();
                services.AddSingleton(options);
                services.AddScoped(sp => new SelfHostedDbContext(sp.GetRequiredService<DbContextOptions<SelfHostedDbContext>>(), sp.GetRequiredService<ITenantProvider>()));
                services.AddScoped<IDbContextFactory<SelfHostedDbContext>, ContextFactory>();
            });
        });
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Fixture", Slug = "fixture" });
        db.Users.Add(new User { Id = person, TenantId = tenant, Username = "member", ApiKey = "ksh_isolated-file-test", PasswordHash = "unused", Role = UserRole.User });
        db.Users.Add(new User { TenantId = tenant, Username = "second", ApiKey = "ksh_isolated-second-member", PasswordHash = "unused", Role = UserRole.User });
        db.UserPermissions.Add(new UserPermissions { UserId = person, TenantId = tenant, HasAllVaultsAccess = false });
        db.UserVaultAccess.Add(new UserVaultAccess { TenantId = tenant, UserId = person, VaultId = sharedVault, CanRead = true, CanWrite = true });
        db.Vaults.AddRange(new Vault { Id = sharedVault, TenantId = tenant, Name = "Shared" }, new Vault { Id = privateVault, TenantId = tenant, Name = "Restricted" });
        db.KnowledgeItems.AddRange(new Knowledge { Id = privateKnowledge, TenantId = tenant, Title = "Private" }, new Knowledge { Id = sharedKnowledge, TenantId = tenant, Title = "Shared" });
        db.KnowledgeVaults.AddRange(new KnowledgeVault { KnowledgeId = privateKnowledge, VaultId = privateVault, TenantId = tenant }, new KnowledgeVault { KnowledgeId = sharedKnowledge, VaultId = sharedVault, TenantId = tenant });
        db.Comments.Add(new KnowledgeComment { Id = comment, TenantId = tenant, KnowledgeId = privateKnowledge, Body = "Fixture" });
        foreach (var id in new[] { sharedFile, mixedFile, orphan })
            db.FileRecords.Add(new FileRecord { Id = id, TenantId = tenant, FileName = "fixture.txt" });
        db.FileAttachments.AddRange(
            new FileAttachment { FileRecordId = sharedFile, KnowledgeId = sharedKnowledge, TenantId = tenant },
            new FileAttachment { FileRecordId = mixedFile, KnowledgeId = sharedKnowledge, TenantId = tenant },
            new FileAttachment { FileRecordId = mixedFile, CommentId = comment, TenantId = tenant });
        db.SaveChanges();
    }

    private HttpClient Member()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "ksh_isolated-file-test");
        return client;
    }

    [Fact]
    public async Task InventoryAndMetadataRequireEveryPersistedOwner()
    {
        using var client = Member();
        var list = await client.GetFromJsonAsync<FileListResponse>("/api/v1/files/?pageSize=1");
        Assert.Equal(1, list!.TotalItems);
        Assert.Equal(sharedFile, Assert.Single(list.Items).Id);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/files/{sharedFile}")).StatusCode);
        foreach (var id in new[] { mixedFile, orphan, Guid.NewGuid() })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{id}")).StatusCode);
        var attachments = await client.GetFromJsonAsync<List<FileMetadataDto>>($"/api/v1/knowledge/{sharedKnowledge}/attachments/");
        Assert.Equal(sharedFile, Assert.Single(attachments!).Id);
    }

    [Fact]
    public async Task WritesCheckEverySourceAndDestinationBeforeEffects()
    {
        using var client = Member();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/v1/comments/{comment}/attachments/", new { fileRecordId = sharedFile })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/files/{sharedFile}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/v1/knowledge/", new { title = "Rejected", content = "Fixture", vaultId = sharedVault, attachmentFileRecordIds = new[] { mixedFile } })).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
        Assert.False(await db.KnowledgeItems.IgnoreQueryFilters().AnyAsync(k => k.Title == "Rejected"));
    }

    [Fact]
    public async Task UnscopedInstallationKeyCannotUsePersonalStaging()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "legacy-file-test");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/files/")).StatusCode);
    }

    [Fact]
    public async Task PersonalStagingTransfersToVaultAndAuthorizedPreserveReturnsCustody()
    {
        using var client = Member();
        using var second = factory.CreateClient();
        second.DefaultRequestHeaders.Add("X-Api-Key", "ksh_isolated-second-member");
        using var upload = new MultipartFormDataContent();
        upload.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("ordinary fixture bytes")), "file", "fixture.bin");
        var created = await client.PostAsync("/api/v1/files/upload", upload);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var file = (await created.Content.ReadFromJsonAsync<FileUploadResult>())!.FileRecordId;
        var route = $"/api/v1/files/{file}";
        Assert.Equal(HttpStatusCode.NotFound, (await second.GetAsync(route)).StatusCode);
        Assert.Equal("ordinary fixture bytes", await client.GetStringAsync(route + "/download"));
        var link = await client.GetFromJsonAsync<System.Text.Json.JsonElement>(route + "/download-url");
        Assert.Equal(route + "/download", link.GetProperty("url").GetString());
        var metadata = await client.GetFromJsonAsync<FileMetadataDto>(route);
        Assert.Equal(route + "/download", metadata!.BlobUri);
        var attach = $"/api/v1/knowledge/{sharedKnowledge}/attachments/";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(attach, new { fileRecordId = file })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.DeleteAsync(attach + file + "?deleteFiles=false")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.DeleteAsync(route)).StatusCode);
    }

    [Fact]
    public async Task MetadataOnlyNamesReadablePlacementsAndRespondsToLiveRevocation()
    {
        using var client = Member();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
        db.KnowledgeVaults.Add(new KnowledgeVault { KnowledgeId = sharedKnowledge, VaultId = privateVault, TenantId = tenant, IsPrimary = true });
        await db.SaveChangesAsync();
        var metadata = await client.GetFromJsonAsync<FileMetadataDto>($"/api/v1/files/{sharedFile}");
        Assert.Equal(sharedVault, metadata!.VaultId);
        var permission = await db.UserVaultAccess.SingleAsync(a => a.UserId == person);
        permission.CanRead = false;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{sharedFile}/download-url")).StatusCode);
    }

    [Fact]
    public async Task OrdinaryReadsExcludeTombstonedCiphertextAndHiddenCommentOwners()
    {
        using var client = Member();
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        db.ShSealedFiles.Add(new ShSealedFile { Id = sharedFile, TenantId = tenant, OriginalFileId = sharedFile, IsDeleted = true });
        var parent = await db.Comments.SingleAsync(c => c.Id == comment);
        parent.KnowledgeId = sharedKnowledge;
        parent.PlatformData = """{"moderationStatus":"Pending"}""";
        await db.SaveChangesAsync();
        foreach (var file in new[] { sharedFile, mixedFile })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{file}/download-url")).StatusCode);
        var listing = await client.GetFromJsonAsync<FileListResponse>("/api/v1/files/");
        Assert.Equal(0, listing!.TotalItems);
    }

    [Fact]
    public async Task CommentDeletionChecksOtherFileOwnersBeforeRemovingAnyLinks()
    {
        using var client = Member();
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        var localComment = new KnowledgeComment { TenantId = tenant, KnowledgeId = sharedKnowledge, Body = "Fixture" };
        db.Comments.Add(localComment);
        db.FileAttachments.Add(new FileAttachment { FileRecordId = mixedFile, TenantId = tenant, CommentId = localComment.Id });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/comments/{localComment.Id}?deleteFiles=false")).StatusCode);
        Assert.True(await db.Comments.AnyAsync(c => c.Id == localComment.Id));
        Assert.True(await db.FileAttachments.AnyAsync(a => a.CommentId == localComment.Id));
    }

    [Fact]
    public async Task SharedPhysicalHistoryRequiresItsTypedOwnerPath()
    {
        using var client = Member();
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        var physical = Guid.NewGuid();
        foreach (var file in new[] { sharedFile, mixedFile })
            db.ShFileObjectReferences.Add(new ShFileObjectReference { TenantId = tenant, FileRecordId = file, BlobStorageId = physical, Sha256 = new string('0', 64) });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{sharedFile}/download-url")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/files/{sharedFile}")).StatusCode);
    }

    [Fact]
    public async Task ActiveSecondaryMembershipHonorsGlobalRestrictionAndLocalGrants()
    {
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        var primary = new Tenant { Name = "Primary", Slug = "primary" };
        db.Tenants.Add(primary);
        (await db.Users.SingleAsync(u => u.Id == person)).TenantId = primary.Id;
        (await db.UserPermissions.SingleAsync(p => p.UserId == person)).TenantId = primary.Id;
        db.UserTenantMemberships.Add(new UserTenantMembership { UserId = person, TenantId = tenant, IsActive = true, Role = UserRole.User });
        await db.SaveChangesAsync();
        using var client = Member();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/files/{sharedFile}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{mixedFile}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/files/{sharedFile}")).StatusCode);
    }

    [Fact]
    public async Task TypedBinaryAndVaultTransitionsRetireOrdinaryAccess()
    {
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        using var client = Member();
        var reference = new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = tenant, OwnerKind = "file", OwnerId = sharedFile, Role = "binary" };
        db.ShPayloadKeyReferences.Add(reference);
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{sharedFile}")).StatusCode);
        db.ShPayloadKeyReferences.Remove(reference);
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink { Id = Guid.NewGuid(), TenantId = tenant, DestinationVaultId = sharedVault });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{sharedFile}")).StatusCode);
    }

    [Fact]
    public async Task ForeignJunctionCannotContributeMetadataAndFilenameOnlyLegacyBytesStayUsable()
    {
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        using var client = Member();
        var file = await db.FileRecords.SingleAsync(f => f.Id == sharedFile);
        file.EncryptedFieldsJson = """{"version":1,"fields":{"fileName":{}}}""";
        await db.SaveChangesAsync();
        var metadata = await client.GetFromJsonAsync<FileMetadataDto>($"/api/v1/files/{sharedFile}");
        Assert.Equal("encrypted-file", metadata!.FileName);
        var privateName = await client.GetFromJsonAsync<FileListResponse>("/api/v1/files/?search=fixture.txt");
        Assert.Empty(privateName!.Items);
        var publicName = await client.GetFromJsonAsync<FileListResponse>("/api/v1/files/?search=encrypted-file");
        Assert.Equal(sharedFile, Assert.Single(publicName!.Items).Id);
        db.FileAttachments.Add(new FileAttachment { TenantId = Guid.NewGuid(), FileRecordId = sharedFile, KnowledgeId = privateKnowledge });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{sharedFile}")).StatusCode);
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("retained")]
    [InlineData("deleted-ordinary")]
    public async Task PhysicalObjectClaimedByAnotherCustodyIsUnavailable(string kind)
    {
        using var client = Member();
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        var physical = Guid.NewGuid();
        db.ShFileObjectReferences.Add(new ShFileObjectReference { TenantId = tenant, FileRecordId = sharedFile, BlobStorageId = physical, Sha256 = new string('0', 64) });
        switch (kind)
        {
            case "stage":
                db.ShSealedFileStages.Add(new ShSealedFileStage { Id = Guid.NewGuid(), TenantId = tenant, BlobStorageId = physical, FileId = mixedFile, ActorId = person, VaultId = privateVault });
                break;
            case "retained":
                db.ShSealedFiles.Add(new ShSealedFile { Id = Guid.NewGuid(), TenantId = tenant, OriginalFileId = Guid.NewGuid(), BlobStorageId = physical, IsDeleted = true });
                break;
            default:
                db.FileRecords.Add(new FileRecord { TenantId = tenant, Id = physical, FileName = "retained", IsDeleted = true });
                break;
        }
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{sharedFile}")).StatusCode);
    }

    [FileAuthorityPostgresFact]
    public async Task ConcurrentGrantChangeCommitsBeforeAttachmentAdmission()
    {
        using var client = Member();
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"UserVaultAccess\" SET \"CanWrite\" = FALSE WHERE \"UserId\" = {person}");
        var pid = await db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        var admission = client.PostAsJsonAsync($"/api/v1/knowledge/{sharedKnowledge}/attachments/", new { fileRecordId = sharedFile });
        using var observer = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await observer.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE {pid} = ANY(pg_blocking_pids(pid))) AS \"Value\"").SingleAsync(timeout.Token))
            await Task.Delay(25, timeout.Token);
        await transaction.CommitAsync();
        using var response = await admission;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [FileAuthorityPostgresFact]
    public async Task AdditiveMigrationPreservesExistingRowsAcrossDownAndUp()
    {
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261211000001_SerializeOrdinaryCustody");
        Assert.Equal(3, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::integer AS \"Value\" FROM \"FileRecords\"").SingleAsync());
        await migrator.MigrateAsync();
        Assert.Equal(3, await db.FileRecords.CountAsync(f => f.StagedByUserId == null));
        using var client = Member();
        var visible = await client.GetFromJsonAsync<FileListResponse>("/api/v1/files/");
        Assert.Equal(sharedFile, Assert.Single(visible!.Items).Id);
    }

    [FileAuthorityPostgresFact]
    public async Task BulkAttachmentAndItsProcessingIntentCommitTogether()
    {
        using var client = Member();
        var request = new { title = "Fault fixture", content = "Synthetic processing text", vaultId = sharedVault, attachmentFileRecordIds = new[] { sharedFile } };
        fault.Armed = true;
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.PostAsJsonAsync("/api/v1/knowledge/", request)).StatusCode);
        using var db = new SelfHostedDbContext(options, new FixtureTenant(tenant));
        Assert.False(await db.KnowledgeItems.AnyAsync(k => k.Title == request.title));
        Assert.False(await db.EnrichmentOutbox.AnyAsync(e => e.TenantId == tenant));
        Assert.Empty(ai.ReceivedCalls());
        Assert.Empty(search.ReceivedCalls());

        fault.Armed = false;
        var success = await client.PostAsJsonAsync("/api/v1/knowledge/", request);
        Assert.Equal(HttpStatusCode.Created, success.StatusCode);
        var item = (await success.Content.ReadFromJsonAsync<CreateKnowledgeResult>())!;
        Assert.True(await db.FileAttachments.AnyAsync(a => a.KnowledgeId == item.Id && a.FileRecordId == sharedFile));
        Assert.True(await db.EnrichmentOutbox.AnyAsync(e => e.TenantId == tenant && e.KnowledgeId == item.Id));
        Assert.Empty(ai.ReceivedCalls());
        Assert.Empty(search.ReceivedCalls());
    }

    private sealed class BulkAttachmentFault : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<FileAttachment>().Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("Synthetic bulk persistence interruption.");
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }

    private sealed class FileAuthorityPostgresFactAttribute : FactAttribute
    {
        public FileAuthorityPostgresFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KNOWZ_TEST_FILE_AUTHORITY_POSTGRES")))
                Skip = "Requires the disposable standalone file authorization PostgreSQL fixture.";
        }
    }

    private sealed class FixtureTenant(Guid id) : ITenantProvider { public Guid TenantId => id; }

    private sealed class ContextFactory(DbContextOptions<SelfHostedDbContext> options, ITenantProvider tenantProvider) : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider);
    }

    public void Dispose()
    {
        factory.Dispose();
        if (postgres != null)
        {
            using var cleanup = new SelfHostedDbContext(options, new FixtureTenant(tenant));
            cleanup.Database.EnsureDeleted();
        }
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
