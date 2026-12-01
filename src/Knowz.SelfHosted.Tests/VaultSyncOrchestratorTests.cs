using Knowz.Core.Interfaces;
using Knowz.Core.Portability;
using Knowz.Core.Schema;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Tests for VaultSyncOrchestrator error paths, status queries, and CRUD operations.
/// Full sync flow tests (pull/push with transactions) are tested via integration tests.
/// </summary>
public class VaultSyncOrchestratorTests : IDisposable
{
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly IPlatformSyncClient _platformClient;
    private readonly VaultSyncOrchestrator _orchestrator;

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid LocalVaultId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RemoteVaultId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public VaultSyncOrchestratorTests()
    {
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(
                Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.TenantId.Returns(TenantId);
        _tenantProvider = tenantProvider;
        _db = new SelfHostedDbContext(options, tenantProvider);

        _platformClient = Substitute.For<IPlatformSyncClient>();
        var logger = Substitute.For<ILogger<VaultSyncOrchestrator>>();
        var files = Substitute.For<IFileSyncService>();
        files.SyncFilesAsync(Arg.Any<VaultSyncLink>(), Arg.Any<CancellationToken>(), Arg.Any<SyncDirection>())
            .Returns(new FileSyncResult { Success = true });

        // Pass null! for VaultScopedExportService and FileSyncService —
        // tests in this class only exercise error paths and CRUD that don't touch those dependencies
        _orchestrator = new VaultSyncOrchestrator(
            _db, tenantProvider, _platformClient,
            null!, files, logger);
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    // --- SyncAsync error paths ---

    [Fact]
    public async Task SyncAsync_NoLinkFound_ReturnsFailure()
    {
        var result = await _orchestrator.SyncAsync(Guid.NewGuid());

        Assert.False(result.Success);
        Assert.Contains("No sync link found", result.Error);
    }

    [Fact]
    public async Task SyncAsync_SyncDisabled_ReturnsFailure()
    {
        var link = CreateSyncLink();
        link.SyncEnabled = false;
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        var result = await _orchestrator.SyncAsync(LocalVaultId);

        Assert.False(result.Success);
        Assert.Contains("disabled", result.Error);
    }

    [Fact]
    public async Task SyncAsync_AlreadyInProgress_ReturnsFailure()
    {
        var link = CreateSyncLink();
        link.LastSyncStatus = VaultSyncStatus.InProgress;
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        await using var liveWorker = await VaultSyncLease.TryAcquireAsync(_db, link.Id, default);
        Assert.NotNull(liveWorker);
        var result = await _orchestrator.SyncAsync(LocalVaultId);

        Assert.False(result.Success);
        Assert.Contains("already in progress", result.Error);
    }

    [Fact]
    public async Task SyncAsync_IncompatibleSchema_SetsStatusToFailed()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        _platformClient.GetSchemaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformSchemaResponse { Version = 999 });

        var result = await _orchestrator.SyncAsync(LocalVaultId);

        Assert.False(result.Success);
        Assert.Contains("not compatible", result.Error);

        var updatedLink = await _db.VaultSyncLinks.FirstAsync(l => l.LocalVaultId == LocalVaultId);
        Assert.Equal(VaultSyncStatus.Failed, updatedLink.LastSyncStatus);
        Assert.Contains("not compatible", updatedLink.LastSyncError);
    }

    [Fact]
    public async Task SyncAsync_SchemaCheckThrows_SetsStatusToFailed()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        _platformClient.GetSchemaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused; remote private path /tenant/customer/body"));

        var result = await _orchestrator.SyncAsync(LocalVaultId);

        Assert.False(result.Success);
        Assert.Contains("Connection refused", result.Error);
        Assert.DoesNotContain("customer", result.Error);

        var updatedLink = await _db.VaultSyncLinks.FirstAsync(l => l.LocalVaultId == LocalVaultId);
        Assert.Equal(VaultSyncStatus.Failed, updatedLink.LastSyncStatus);
    }

    [Fact]
    public async Task SyncAsync_SetsStatusToInProgress_BeforeSchemaCheck()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        VaultSyncStatus capturedStatus = VaultSyncStatus.NotSynced;
        _platformClient.GetSchemaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                // Capture the link's status at the time of the schema check
                var dbLink = await _db.VaultSyncLinks.FirstAsync(l => l.LocalVaultId == LocalVaultId);
                capturedStatus = dbLink.LastSyncStatus;
                throw new Exception("test abort");
            });

        await _orchestrator.SyncAsync(LocalVaultId);

        Assert.Equal(VaultSyncStatus.InProgress, capturedStatus);
    }

    [Fact]
    public async Task SyncAsync_ReportsDuration()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        _platformClient.GetSchemaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformSchemaResponse { Version = 999 });

        var result = await _orchestrator.SyncAsync(LocalVaultId);

        Assert.True(result.Duration.TotalMilliseconds >= 0);
    }

    // --- GetStatusAsync ---

    [Fact]
    public async Task GetStatusAsync_ReturnsNull_WhenNoLinkExists()
    {
        var status = await _orchestrator.GetStatusAsync(Guid.NewGuid());
        Assert.Null(status);
    }

    [Fact]
    public async Task GetStatusAsync_ReturnsStatus_WhenLinkExists()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        _db.Vaults.Add(new Knowz.Core.Entities.Vault
        {
            Id = LocalVaultId, TenantId = TenantId, Name = "TestVault"
        });
        await _db.SaveChangesAsync();

        var status = await _orchestrator.GetStatusAsync(LocalVaultId);

        Assert.NotNull(status);
        Assert.Equal(LocalVaultId, status.LocalVaultId);
        Assert.Equal("TestVault", status.LocalVaultName);
        Assert.Equal(RemoteVaultId, status.RemoteVaultId);
        Assert.Equal("https://api.knowz.io", status.PlatformApiUrl);
        Assert.True(status.SyncEnabled);
    }

    [Fact]
    public async Task GetStatusAsync_ReturnsUnknown_WhenVaultNotFound()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        var status = await _orchestrator.GetStatusAsync(LocalVaultId);

        Assert.NotNull(status);
        Assert.Equal("Unknown", status.LocalVaultName);
    }

    // --- ListLinksAsync ---

    [Fact]
    public async Task ListLinksAsync_ReturnsEmpty_WhenNoLinks()
    {
        var links = await _orchestrator.ListLinksAsync();
        Assert.Empty(links);
    }

    [Fact]
    public async Task ListLinksAsync_ReturnsAllLinks()
    {
        var vault1Id = Guid.NewGuid();
        var vault2Id = Guid.NewGuid();

        _db.VaultSyncLinks.Add(CreateSyncLink(vault1Id));
        _db.VaultSyncLinks.Add(CreateSyncLink(vault2Id));
        _db.Vaults.Add(new Knowz.Core.Entities.Vault { Id = vault1Id, TenantId = TenantId, Name = "Vault1" });
        _db.Vaults.Add(new Knowz.Core.Entities.Vault { Id = vault2Id, TenantId = TenantId, Name = "Vault2" });
        await _db.SaveChangesAsync();

        var links = await _orchestrator.ListLinksAsync();

        Assert.Equal(2, links.Count);
    }

    // --- EstablishLinkAsync ---

    [Fact]
    public async Task EstablishLinkAsync_CreatesLink()
    {
        _db.Vaults.Add(new Knowz.Core.Entities.Vault
        {
            Id = LocalVaultId, TenantId = TenantId, Name = "TestVault"
        });
        await _db.SaveChangesAsync();

        _platformClient.RegisterPartnerAsync(
            Arg.Any<VaultSyncLink>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var request = new EstablishSyncLinkRequest
        {
            LocalVaultId = LocalVaultId,
            RemoteVaultId = RemoteVaultId,
            PlatformApiUrl = "https://api.knowz.io",
            ApiKey = "test-key",
        };

        var status = await _orchestrator.EstablishLinkAsync(request);

        Assert.NotNull(status);
        Assert.Equal(LocalVaultId, status.LocalVaultId);
        Assert.Equal("TestVault", status.LocalVaultName);
        Assert.Equal(RemoteVaultId, status.RemoteVaultId);

        var savedLink = await _db.VaultSyncLinks.FirstOrDefaultAsync(l => l.LocalVaultId == LocalVaultId);
        Assert.NotNull(savedLink);
        Assert.Equal("https://api.knowz.io", savedLink.PlatformApiUrl);
    }

    [Fact]
    public async Task EstablishLinkAsync_SucceedsEvenIfRegistrationFails()
    {
        _db.Vaults.Add(new Knowz.Core.Entities.Vault
        {
            Id = LocalVaultId, TenantId = TenantId, Name = "TestVault"
        });
        await _db.SaveChangesAsync();

        _platformClient.RegisterPartnerAsync(
            Arg.Any<VaultSyncLink>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Platform unreachable"));

        var request = new EstablishSyncLinkRequest
        {
            LocalVaultId = LocalVaultId,
            RemoteVaultId = RemoteVaultId,
            PlatformApiUrl = "https://api.knowz.io",
            ApiKey = "test-key",
        };

        // Should still succeed — registration failure is non-fatal
        var status = await _orchestrator.EstablishLinkAsync(request);
        Assert.NotNull(status);

        var savedLink = await _db.VaultSyncLinks.FirstOrDefaultAsync(l => l.LocalVaultId == LocalVaultId);
        Assert.NotNull(savedLink);
    }

    [Fact]
    public async Task EstablishLinkAsync_ThrowsWhenVaultNotFound()
    {
        var request = new EstablishSyncLinkRequest { LocalVaultId = Guid.NewGuid() };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _orchestrator.EstablishLinkAsync(request));
    }

    [Fact]
    public async Task EstablishLinkAsync_ThrowsWhenDuplicate()
    {
        _db.Vaults.Add(new Knowz.Core.Entities.Vault
        {
            Id = LocalVaultId, TenantId = TenantId, Name = "TestVault"
        });
        _db.VaultSyncLinks.Add(CreateSyncLink());
        await _db.SaveChangesAsync();

        var request = new EstablishSyncLinkRequest
        {
            LocalVaultId = LocalVaultId,
            RemoteVaultId = Guid.NewGuid(),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _orchestrator.EstablishLinkAsync(request));
    }

    // --- RemoveLinkAsync ---

    [Fact]
    public async Task RemoveLinkAsync_ReturnsTrue_WhenExists()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        await _db.SaveChangesAsync();

        var removed = await _orchestrator.RemoveLinkAsync(LocalVaultId);
        Assert.True(removed);

        var remaining = await _db.VaultSyncLinks.CountAsync();
        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task RemoveLinkAsync_ReturnsFalse_WhenNotFound()
    {
        var removed = await _orchestrator.RemoveLinkAsync(Guid.NewGuid());
        Assert.False(removed);
    }

    [Fact]
    public async Task RemoveLinkAsync_RemovesAssociatedTombstones()
    {
        var link = CreateSyncLink();
        _db.VaultSyncLinks.Add(link);
        _db.SyncTombstones.Add(new SyncTombstone
        {
            VaultSyncLinkId = link.Id,
            EntityType = "Knowledge",
            LocalEntityId = Guid.NewGuid(),
            DeletedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        await _orchestrator.RemoveLinkAsync(LocalVaultId);

        var tombstones = await _db.SyncTombstones.CountAsync();
        Assert.Equal(0, tombstones);
    }

    // --- Partial-run honesty (G7 / #1044) ---
    // Lane order is pull → push → files. Whenever a lane does not run, the run's Details
    // must say so; a Partial flag alone does not tell the operator which lanes were skipped.

    [Fact]
    public async Task SyncAsync_FullPartialOnPull_ReportsPushSkippedAndFilesSkipped()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        _platformClient.ExportDeltaAsync(
                Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(MakeDeltaPackage(VaultSyncOrchestrator.BulkItemCap + 50));

        var result = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.Full);

        Assert.True(result.Success);
        Assert.True(result.Partial);
        Assert.Contains(VaultSyncOrchestrator.PushSkippedDetail, result.Details);
        Assert.Contains(VaultSyncOrchestrator.FilesSkippedPartialDetail, result.Details);
        // Push never ran, so the platform must not have received a push.
        await _platformClient.DidNotReceive().ImportDeltaAsync(
            Arg.Any<VaultSyncLink>(), Arg.Any<Knowz.Core.Portability.PortableExportPackage>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SyncAsync_FullPartialOnPush_ReportsFilesSkippedButNotPushSkipped()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        // Nothing to pull, so the whole budget is available to push.
        _platformClient.ExportDeltaAsync(
                Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(MakeDeltaPackage(0));
        _platformClient.ImportDeltaAsync(
                Arg.Any<VaultSyncLink>(), Arg.Any<Knowz.Core.Portability.PortableExportPackage>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => new PlatformImportResponse
            {
                Success = true,
                Accepted = ci.Arg<Knowz.Core.Portability.PortableExportPackage>().Data.KnowledgeItems.Count,
                ServerTimestamp = DateTime.UtcNow,
            });
        for (var i = 0; i < VaultSyncOrchestrator.BulkItemCap + 1; i++)
            SeedLocalKnowledge(Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-i));
        var orchestrator = CreateOrchestratorWithRealExport();

        var result = await orchestrator.SyncAsync(LocalVaultId, SyncDirection.Full);

        Assert.True(result.Success);
        Assert.True(result.Partial);
        Assert.Equal(VaultSyncOrchestrator.BulkItemCap, result.PushAccepted);
        Assert.DoesNotContain(VaultSyncOrchestrator.PushSkippedDetail, result.Details);
        Assert.Contains(VaultSyncOrchestrator.FilesSkippedPartialDetail, result.Details);
    }

    [Fact]
    public async Task SyncAsync_PullOnly_RequestsIncomingFileBytes()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        _platformClient.ExportDeltaAsync(
                Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(MakeDeltaPackage(1));

        var result = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);

        Assert.True(result.Success);
        Assert.False(result.Partial);
        Assert.Contains(result.Details, detail => detail.StartsWith("Files:"));
        Assert.DoesNotContain(VaultSyncOrchestrator.FilesSkippedPartialDetail, result.Details);
        Assert.DoesNotContain(VaultSyncOrchestrator.PushSkippedDetail, result.Details);
    }

    [Fact]
    public async Task PullCoalescesSameNamedTagsAndPreservesItemTagMembership()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        var package = MakeDeltaPackage(1);
        var first = new PortableTag { Id = Guid.NewGuid(), Name = "Sample tag" };
        var duplicate = new PortableTag { Id = Guid.NewGuid(), Name = first.Name };
        package.Data.Tags.AddRange([first, duplicate]);
        package.Data.KnowledgeItems[0].TagIds.AddRange([first.Id, duplicate.Id]);
        _platformClient.ExportDeltaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(package);

        await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);

        Assert.Single(await _db.Tags.ToListAsync());
        var stored = await _db.KnowledgeItems.Include(k => k.Tags).SingleAsync();
        Assert.Equal(first.Name, Assert.Single(stored.Tags).Name);
    }

    [Fact]
    public async Task TwoCappedPullsResumeAtRemainingItems()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        var package = MakeDeltaPackage(VaultSyncOrchestrator.BulkItemCap + 3);
        _platformClient.ExportDeltaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
                System.Text.Json.JsonSerializer.Deserialize<PortableExportPackage>(
                    System.Text.Json.JsonSerializer.Serialize(package))!);

        var first = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.True(first.Partial);
        await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.Equal(package.Data.KnowledgeItems.Count, await _db.KnowledgeItems.CountAsync());
    }

    [Fact]
    public async Task PullKeepsMetadataAndEveryEntityMembershipOnTheLinkedItem()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        var package = MakeDeltaPackage(1);
        var person = new PortablePerson { Id = Guid.NewGuid(), Name = "Person" };
        var location = new PortableLocation { Id = Guid.NewGuid(), Name = "Place" };
        var activity = new PortableEvent { Id = Guid.NewGuid(), Name = "Event" };
        package.Data.Persons.Add(person);
        package.Data.Locations.Add(location);
        package.Data.Events.Add(activity);
        var record = package.Data.KnowledgeItems[0];
        record.PersonIds.Add(person.Id);
        record.LocationIds.Add(location.Id);
        record.EventIds.Add(activity.Id);
        record.ExtensionData = new() { ["sourceCategory"] = System.Text.Json.JsonSerializer.SerializeToElement("Research") };
        _platformClient.ExportDeltaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(package);
        var result = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.True(result.Success, result.Error);
        Assert.True(await _db.KnowledgePersons.AnyAsync(p => p.KnowledgeId == record.Id && p.PersonId == person.Id));
        Assert.True(await _db.KnowledgeLocations.AnyAsync(p => p.KnowledgeId == record.Id && p.LocationId == location.Id));
        Assert.True(await _db.KnowledgeEvents.AnyAsync(p => p.KnowledgeId == record.Id && p.EventId == activity.Id));
        Assert.Contains("Research", (await _db.KnowledgeItems.SingleAsync()).PlatformData);
    }

    [Fact]
    public async Task PullAfterIndependentEditsReportsConflictAndKeepsLocalText()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        var source = MakeDeltaPackage(1);
        _platformClient.ExportDeltaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
                System.Text.Json.JsonSerializer.Deserialize<PortableExportPackage>(System.Text.Json.JsonSerializer.Serialize(source))!);
        Assert.True((await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly)).Success);
        var local = await _db.KnowledgeItems.SingleAsync();
        local.Content = "Here";
        await _db.SaveChangesAsync();
        source.Data.KnowledgeItems[0].Content = "There";
        source.Data.KnowledgeItems[0].UpdatedAt = DateTime.UtcNow.AddMinutes(2);
        var result = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.True(result.Partial);
        Assert.Contains(result.Details, d => d.Contains(local.Id.ToString()));
        Assert.Equal("Here", (await _db.KnowledgeItems.AsNoTracking().SingleAsync()).Content);
    }

    [Fact]
    public async Task ChangedCommentArrivesWhenTheNoteBodyAndTimestampAreUnchanged()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        var source = MakeDeltaPackage(1);
        var item = source.Data.KnowledgeItems[0];
        var comment = new PortableKnowledgeComment { Id = Guid.NewGuid(), KnowledgeId = item.Id, Body = "Initial",
            CreatedAt = item.CreatedAt, UpdatedAt = item.UpdatedAt };
        source.Data.Comments.Add(comment);
        _platformClient.ExportDeltaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
                System.Text.Json.JsonSerializer.Deserialize<PortableExportPackage>(System.Text.Json.JsonSerializer.Serialize(source))!);
        Assert.True((await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly)).Success);
        comment.Body = "Updated reply";
        comment.UpdatedAt = comment.UpdatedAt.AddMinutes(1);
        var result = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.True(result.Success, result.Error);
        Assert.Equal(comment.Body, (await _db.Comments.AsNoTracking().SingleAsync()).Body);

        // A reviewed moderation-only edit can keep the same comment and knowledge timestamps.
        comment.ExtensionData = new() { ["moderationStatus"] = System.Text.Json.JsonSerializer.SerializeToElement("Hidden") };
        var moderation = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.True(moderation.Success);
        var retained = await _db.Comments.AsNoTracking().SingleAsync();
        Assert.Equal("Hidden", VaultScopedExportService.MapComment(retained).ExtensionData!["moderationStatus"].GetString());

    }

    [Fact]
    public async Task ARemoteDeletionPreservesAnIndependentlyEditedLocalNote()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        var source = MakeDeltaPackage(1);
        var id = source.Data.KnowledgeItems[0].Id;
        _platformClient.ExportDeltaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
                System.Text.Json.JsonSerializer.Deserialize<PortableExportPackage>(System.Text.Json.JsonSerializer.Serialize(source))!);
        Assert.True((await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly)).Success);
        var local = await _db.KnowledgeItems.SingleAsync();
        local.Content = "Pending local change";
        await _db.SaveChangesAsync();
        source.Data.KnowledgeItems.Clear();
        source.Tombstones = [new() { EntityType = "Knowledge", EntityId = id, DeletedAt = DateTime.UtcNow.AddMinutes(10) }];
        var result = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.True(result.Partial);
        Assert.Equal("Pending local change", (await _db.KnowledgeItems.AsNoTracking().SingleAsync()).Content);
    }

    [Fact]
    public async Task UnlinkedExistingRecordNeedsOwnerAuthorityBeforeAddingAnotherVault()
    {
        SeedLinkAndVault();
        StubCompatibleSchema();
        var source = MakeDeltaPackage(1);
        var record = source.Data.KnowledgeItems.Single();
        var previousVault = Guid.NewGuid();
        _db.Vaults.Add(new() { Id = previousVault, TenantId = TenantId, Name = "Existing vault" });
        _db.KnowledgeItems.Add(new() { Id = record.Id, TenantId = TenantId, Title = record.Title, Content = record.Content });
        _db.KnowledgeVaults.Add(new() { TenantId = TenantId, KnowledgeId = record.Id, VaultId = previousVault });
        await _db.SaveChangesAsync();
        _platformClient.ExportDeltaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<DateTime?>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(source);
        var result = await _orchestrator.SyncAsync(LocalVaultId, SyncDirection.PullOnly);
        Assert.True(result.Partial);
        Assert.Contains(result.Details, detail => detail.Contains(record.Id.ToString()));
        Assert.False(await _db.KnowledgeVaults.AnyAsync(v => v.KnowledgeId == record.Id && v.VaultId == LocalVaultId));
    }

    // --- Helpers ---

    private void SeedLinkAndVault()
    {
        _db.Vaults.Add(new Knowz.Core.Entities.Vault { Id = LocalVaultId, TenantId = TenantId, Name = "Local" });
        _db.VaultSyncLinks.Add(CreateSyncLink());
        _db.SaveChanges();
    }

    private void StubCompatibleSchema() =>
        _platformClient.GetSchemaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformSchemaResponse
            {
                Version = CoreSchema.Version,
                MinReadableVersion = CoreSchema.Version,
            });

    private VaultSyncOrchestrator CreateOrchestratorWithRealExport()
    {
        var exportService = new VaultScopedExportService(
            _db, _tenantProvider, Substitute.For<ILogger<VaultScopedExportService>>());
        return new VaultSyncOrchestrator(
            _db, _tenantProvider, _platformClient,
            exportService, fileSyncService: null!,
            Substitute.For<ILogger<VaultSyncOrchestrator>>());
    }

    private void SeedLocalKnowledge(Guid id, DateTime updatedAt)
    {
        _db.KnowledgeItems.Add(new Knowz.Core.Entities.Knowledge
        {
            Id = id,
            TenantId = TenantId,
            Title = $"Local-{id:N}",
            Content = "content",
            CreatedAt = updatedAt.AddDays(-1),
            UpdatedAt = updatedAt,
        });
        _db.KnowledgeVaults.Add(new Knowz.Core.Entities.KnowledgeVault
        {
            KnowledgeId = id,
            VaultId = LocalVaultId,
            IsPrimary = true,
        });
        _db.SaveChanges();
    }

    private static PortableExportPackage MakeDeltaPackage(int itemCount)
    {
        var t = DateTime.UtcNow;
        var items = new List<PortableKnowledge>();
        for (var i = 0; i < itemCount; i++)
        {
            items.Add(new PortableKnowledge
            {
                Id = Guid.NewGuid(),
                Title = $"Remote-{i}",
                Content = $"content-{i}",
                CreatedAt = t.AddSeconds(i),
                UpdatedAt = t.AddSeconds(i),
            });
        }
        return new PortableExportPackage
        {
            SchemaVersion = CoreSchema.Version,
            SourceEdition = "platform",
            SourceTenantId = Guid.NewGuid(),
            ExportedAt = t,
            SyncCursor = t,
            IsIncrementalSync = true,
            Metadata = new PortableExportMetadata { TotalKnowledgeItems = itemCount },
            Data = new PortableExportData { KnowledgeItems = items },
            Tombstones = new List<SyncTombstoneDto>(),
        };
    }

    private static VaultSyncLink CreateSyncLink(Guid? vaultId = null) => new()
    {
        LocalVaultId = vaultId ?? LocalVaultId,
        RemoteVaultId = RemoteVaultId,
        RemoteTenantId = Guid.NewGuid(),
        PlatformApiUrl = "https://api.knowz.io",
        ApiKeyEncrypted = "test-key",
        SyncEnabled = true,
        LastSyncStatus = VaultSyncStatus.NotSynced,
    };
}
