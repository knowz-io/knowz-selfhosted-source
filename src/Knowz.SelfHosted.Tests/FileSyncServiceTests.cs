using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Application.Validators;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// NodeID FIX_SelfHostedFileSyncAuth — the mothership file lane must authenticate exactly like
/// the entity lane: PlatformConnection decrypt, registered "KnowzPlatformSync" client, URL
/// re-validation, 10-minute instance timeout. No live mothership; an HttpMessageHandler stub
/// records every outbound request.
/// </summary>
public class FileSyncServiceTests : IDisposable
{
    private const string BaseUrl = "https://api.test.knowz.io";
    private const string ApiKey = "ukz_test_filesync_plaintext_key_0123";
    private const string NamedClient = "KnowzPlatformSync";

    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid LocalVaultId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid RemoteVaultId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid ConnectionId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid RemoteFileId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");

    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly IDataProtectionProvider _dataProtection = new EphemeralDataProtectionProvider();
    private readonly IFileStorageProvider _storage = Substitute.For<IFileStorageProvider>();
    private readonly RecordingHandler _handler = new();
    private readonly List<HttpClient> _createdClients = new();
    private readonly IHttpClientFactory _factory = Substitute.For<IHttpClientFactory>();

    public FileSyncServiceTests()
    {
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _tenantProvider = Substitute.For<ITenantProvider>();
        _tenantProvider.TenantId.Returns(TenantId);
        _db = new SelfHostedDbContext(options, _tenantProvider);

        // Mirror the Program.cs registration: 30s timeout, 50 MB buffer. Every name is honoured
        // so a wrong name (e.g. the old unregistered "PlatformSync") is caught by assertion, not by
        // an accidental null client.
        _factory.CreateClient(Arg.Any<string>()).Returns(_ =>
        {
            var client = new HttpClient(_handler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(30),
                MaxResponseContentBufferSize = 50 * 1024 * 1024,
            };
            _createdClients.Add(client);
            return client;
        });
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------------ helpers

    private string Protect(string plaintext, Guid tenantId) =>
        _dataProtection
            .CreateProtector(PlatformConnectionService.MasterPurpose)
            .CreateProtector($"{PlatformConnectionService.MasterPurpose}.{tenantId}")
            .Protect(plaintext);

    private static IUrlValidator OkValidator()
    {
        var v = Substitute.For<IUrlValidator>();
        v.ValidatePlatformUrl(Arg.Any<string>()).Returns(new UrlValidationResult(true, null));
        return v;
    }

    private (FileSyncService service, PlatformSyncCredentialResolver resolver) Build(IUrlValidator? validator = null)
    {
        var resolver = new PlatformSyncCredentialResolver(
            _factory, _dataProtection, validator ?? OkValidator(), _db,
            Substitute.For<ILogger<PlatformSyncCredentialResolver>>());
        var service = new FileSyncService(
            _db, _tenantProvider, _storage, resolver,
            Substitute.For<ILogger<FileSyncService>>());
        return (service, resolver);
    }

    private VaultSyncLink SeedConnectionLink(string? apiKeyProtected = null)
    {
        var creator = new User { TenantId = TenantId, Username = "sync-fixture", Role = UserRole.Admin, IsActive = true };
        _db.Tenants.Add(new() { Id = TenantId, Name = "Sync fixture", Slug = "sync-fixture" }); _db.Users.Add(creator);
        _db.UserTenantMemberships.Add(new() { UserId = creator.Id, TenantId = TenantId, Role = UserRole.Admin, IsActive = true });
        _db.Vaults.Add(new() { Id = LocalVaultId, TenantId = TenantId, Name = "Sync fixture vault" });
        _db.PlatformConnections.Add(new PlatformConnection
        {
            Id = ConnectionId,
            TenantId = TenantId,
            PlatformApiUrl = BaseUrl,
            ApiKeyProtected = apiKeyProtected ?? Protect(ApiKey, TenantId),
            ApiKeyLast4 = ApiKey[^4..],
            CreatedByUserId = creator.Id,
        });
        var link = new VaultSyncLink
        {
            LocalVaultId = LocalVaultId,
            RemoteVaultId = RemoteVaultId,
            RemoteTenantId = Guid.NewGuid(),
            PlatformConnectionId = ConnectionId,
        };
        _db.VaultSyncLinks.Add(link);
        _db.SaveChanges();
        return link;
    }

    private VaultSyncLink SeedLegacyLink()
    {
#pragma warning disable CS0618
        var link = new VaultSyncLink
        {
            LocalVaultId = LocalVaultId,
            RemoteVaultId = RemoteVaultId,
            RemoteTenantId = Guid.NewGuid(),
            PlatformConnectionId = null,
            PlatformApiUrl = BaseUrl,
            ApiKeyEncrypted = ApiKey,
        };
#pragma warning restore CS0618
        _db.VaultSyncLinks.Add(link);
        _db.SaveChanges();
        return link;
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static string EmptyManifest() =>
        "{\"success\":true,\"data\":{\"files\":[],\"serverTimestamp\":\"2026-09-04T00:00:00Z\"}}";

    private static string ManifestWith(Guid fileId, long size) =>
        "{\"success\":true,\"data\":{\"files\":[{\"fileRecordId\":\"" + fileId +
        "\",\"attachments\":[],\"fileName\":\"notes.txt\",\"sizeBytes\":" + size +
        ",\"contentType\":\"text/plain\",\"updatedAt\":\"2026-09-01T00:00:00Z\"}],\"serverTimestamp\":\"2026-09-04T00:00:00Z\"}}";

    private static string? ApiKeyHeader(HttpRequestMessage req) =>
        req.Headers.TryGetValues("X-Api-Key", out var v) ? string.Join(",", v) : null;

    // ------------------------------------------------------------------ VERIFY-FS1

    [Fact]
    public async Task SyncFiles_ConnectionLink_SendsDecryptedPlaintextKey_NeverCiphertext()
    {
        var link = SeedConnectionLink();
        var ciphertext = _db.PlatformConnections.Single().ApiKeyProtected;
        _handler.ResponseFactory = _ => Json(EmptyManifest());
        var (service, _) = Build();

        var result = await service.SyncFilesAsync(link);

        Assert.True(result.Success, string.Join(" | ", result.Errors));
        var req = Assert.Single(_handler.Requests);
        Assert.Equal(ApiKey, ApiKeyHeader(req));
        Assert.NotEqual(ciphertext, ApiKeyHeader(req));
        Assert.DoesNotContain(ciphertext, req.Headers.ToString());
    }

    // ------------------------------------------------------------------ VERIFY-FS2

    [Fact]
    public async Task SyncFiles_LegacyLink_StillAuthenticatesFromObsoleteColumns()
    {
        var link = SeedLegacyLink();
        _handler.ResponseFactory = _ => Json(EmptyManifest());
        var (service, _) = Build();

        var result = await service.SyncFilesAsync(link);

        Assert.True(result.Success, string.Join(" | ", result.Errors));
        var req = Assert.Single(_handler.Requests);
        Assert.Equal(ApiKey, ApiKeyHeader(req));
        Assert.Equal(new Uri($"{BaseUrl}/api/v1/sync/vaults/{RemoteVaultId}/files/manifest"), req.RequestUri);
    }

    // ------------------------------------------------------------------ VERIFY-FS3

    [Fact]
    public async Task SyncFiles_UsesRegisteredNamedClient_NotUnregisteredPlatformSync()
    {
        var link = SeedConnectionLink();
        _handler.ResponseFactory = _ => Json(EmptyManifest());
        var (service, _) = Build();

        await service.SyncFilesAsync(link);

        _factory.Received().CreateClient(NamedClient);
        _factory.DidNotReceive().CreateClient("PlatformSync");
        Assert.Equal(NamedClient, PlatformSyncCredentialResolver.HttpClientName);
    }

    // ------------------------------------------------------------------ VERIFY-FS4

    [Fact]
    public async Task SyncFiles_OverridesInstanceTimeoutToTenMinutes_OnEveryFileClient()
    {
        var link = SeedConnectionLink();
        _handler.ResponseFactory = req =>
            req.RequestUri!.AbsolutePath.EndsWith("/manifest")
                ? Json(ManifestWith(RemoteFileId, 11))
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("hello-bytes") };
        _storage.UploadAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("ok");
        var (service, _) = Build();

        await service.SyncFilesAsync(link);

        Assert.Equal(2, _createdClients.Count); // manifest + one download
        Assert.All(_createdClients, c => Assert.Equal(TimeSpan.FromMinutes(10), c.Timeout));
    }

    // ------------------------------------------------------------------ VERIFY-FS5

    [Fact]
    public async Task SyncFiles_InvalidPlatformUrl_NoHttp_SameErrorClassAsPlatformSyncClient()
    {
        var link = SeedConnectionLink();
        var validator = Substitute.For<IUrlValidator>();
        validator.ValidatePlatformUrl(Arg.Any<string>())
            .Returns(new UrlValidationResult(false, "Host not on allowlist", UrlValidationErrorCode.NotAllowlisted));
        _handler.ResponseFactory = _ => Json(EmptyManifest());
        var (service, resolver) = Build(validator);

        var result = await service.SyncFilesAsync(link);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => e.Contains("Platform URL is no longer allowed"));
        Assert.Empty(_handler.Requests);
        // Same exception class as PlatformSyncClient.CreateClient.
        var ex = Assert.Throws<InvalidOperationException>(() => resolver.CreatePlatformHttpClient(link));
        Assert.Contains("no longer allowed", ex.Message);
        Assert.DoesNotContain(ApiKey, ex.ToString());
    }

    // ------------------------------------------------------------------ VERIFY-FS6

    [Fact]
    public async Task SyncFiles_CorruptCiphertext_NoHttp_ReportsCorruptCredentialMessage()
    {
        var link = SeedConnectionLink(apiKeyProtected: "not-a-dataprotection-payload");
        _handler.ResponseFactory = _ => Json(EmptyManifest());
        var (service, _) = Build();

        var result = await service.SyncFilesAsync(link);

        Assert.False(result.Success);
        Assert.Contains(PlatformConnectionService.MsgCorruptCiphertext, result.Errors);
        Assert.Empty(_handler.Requests);
        Assert.DoesNotContain(result.Errors, e => e.Contains("not-a-dataprotection-payload"));
    }

    [Fact]
    public async Task SyncFiles_MissingConnectionRow_NoHttp()
    {
        var link = new VaultSyncLink
        {
            LocalVaultId = LocalVaultId, RemoteVaultId = RemoteVaultId,
            RemoteTenantId = Guid.NewGuid(), PlatformConnectionId = Guid.NewGuid(),
        };
        _db.VaultSyncLinks.Add(link);
        _db.SaveChanges();
        var (service, _) = Build();

        var result = await service.SyncFilesAsync(link);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => e.Contains("Platform connection not found"));
        Assert.Empty(_handler.Requests);
    }

    // ------------------------------------------------------------------ stream download proof

    [Fact]
    public async Task CommentAttachmentKeepsBothOwnersAndAnUnchangedRepeatDoesNotDownload()
    {
        var link = SeedConnectionLink();
        var itemId = Guid.NewGuid();
        var commentId = Guid.NewGuid();
        _db.KnowledgeItems.Add(new() { Id = itemId, TenantId = TenantId, Title = "Owner", Content = "Note" });
        _db.KnowledgeVaults.Add(new() { TenantId = TenantId, KnowledgeId = itemId, VaultId = LocalVaultId });
        _db.Comments.Add(new() { Id = commentId, KnowledgeId = itemId, TenantId = TenantId, Body = "Comment" });
        await _db.SaveChangesAsync();
        var manifest = ManifestWith(RemoteFileId, 4).Replace("\"fileName\":", $"\"attachments\":[{{\"knowledgeId\":\"{itemId}\",\"commentId\":\"{commentId}\"}}],\"fileName\":");
        _handler.ResponseFactory = req => req.RequestUri!.AbsolutePath.EndsWith("/manifest")
            ? Json(manifest) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("data"u8.ToArray()) };
        _storage.UploadAsync(TenantId, Arg.Any<Guid>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => { ci.Arg<Stream>().CopyTo(Stream.Null); return "stored"; });
        _storage.DownloadAsync(TenantId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
            ((Stream)new MemoryStream("data"u8.ToArray()), "text/plain", "owner.txt"));
        var (service, _) = Build();
        var first = await service.SyncFilesAsync(link);
        Assert.True(first.Success, string.Join(" | ", first.Errors));
        Assert.Equal(4, first.BytesTransferred);
        Assert.True(await _db.FileAttachments.AnyAsync(a => a.FileRecordId == RemoteFileId && a.CommentId == commentId && a.KnowledgeId == itemId));
        var repeat = await service.SyncFilesAsync(link);
        Assert.True(repeat.Success);
        Assert.Equal(0, repeat.Downloaded);
    }

    [Fact]
    public async Task LargeAttachmentIsRequestedAndMissingBytesIdentifyTheFile()
    {
        var link = SeedConnectionLink();
        link.LastPullCursor = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        _handler.ResponseFactory = request => request.RequestUri!.AbsolutePath.EndsWith("/manifest")
            ? Json(ManifestWith(RemoteFileId, 183_802_634))
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        var (service, _) = Build();

        var result = await service.SyncFilesAsync(link);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Contains(RemoteFileId.ToString()));
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Empty(_handler.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task SyncFiles_DownloadsStreamedBytesThroughApi_AndCreatesLocalFileRecord()
    {
        var link = SeedConnectionLink();
        string? stored = null;
        _handler.ResponseFactory = req =>
            req.RequestUri!.AbsolutePath.EndsWith("/manifest")
                ? Json(ManifestWith(RemoteFileId, 11))
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("hello-bytes", Encoding.UTF8, "text/plain")
                };
        _storage.UploadAsync(TenantId, Arg.Any<Guid>(), Arg.Any<Stream>(), "text/plain", Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                using var reader = new StreamReader(ci.Arg<Stream>());
                stored = reader.ReadToEnd();
                return "ok";
            });
        _storage.DownloadAsync(TenantId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => ((Stream)new MemoryStream(Encoding.UTF8.GetBytes(stored!)), "text/plain", "notes.txt"));
        var (service, _) = Build();

        var result = await service.SyncFilesAsync(link);

        Assert.True(result.Success, string.Join(" | ", result.Errors));
        Assert.Equal(1, result.Downloaded);
        Assert.Equal("hello-bytes", stored);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.All(_handler.Requests, r => Assert.Equal(ApiKey, ApiKeyHeader(r)));
        Assert.Equal(
            new Uri($"{BaseUrl}/api/v1/sync/vaults/{RemoteVaultId}/files/{RemoteFileId}"),
            _handler.Requests[1].RequestUri);
        var record = await _db.FileRecords.FindAsync(RemoteFileId);
        Assert.NotNull(record);
        Assert.Equal("notes.txt", record!.FileName);
        Assert.Equal(TenantId, record.TenantId);
    }

    [Fact]
    public async Task SyncFiles_ManifestServerError_ErrorTextNeverContainsKey()
    {
        var link = SeedConnectionLink();
        _handler.ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom")
        };
        var (service, _) = Build();

        var result = await service.SyncFilesAsync(link);

        Assert.False(result.Success);
        Assert.NotEmpty(result.Errors);
        Assert.DoesNotContain(result.Errors, e => e.Contains(ApiKey));
    }

    [Theory]
    [InlineData(SyncDirection.PushOnly)]
    [InlineData(SyncDirection.PullOnly)]
    public async Task DirectionControlsBytesAndPushSendsScopedOwnersAndVerifiedReceipt(SyncDirection direction)
    {
        var link = SeedConnectionLink();
        var item = new Knowledge { TenantId = TenantId, Title = "Local owner" };
        var remoteItem = Guid.NewGuid();
        var localFile = new FileRecord { TenantId = TenantId, FileName = "proof.txt", SizeBytes = 4, ContentType = "text/plain" };
        var comment = new KnowledgeComment { TenantId = TenantId, KnowledgeId = item.Id, Body = "Comment" };
        _db.KnowledgeItems.Add(item);
        _db.Comments.Add(comment);
        _db.KnowledgeVaults.Add(new() { KnowledgeId = item.Id, VaultId = LocalVaultId }); // Older valid junction
        _db.VaultSyncItemStates.Add(new() { VaultSyncLinkId = link.Id, RemoteId = remoteItem, LocalId = item.Id });
        _db.FileRecords.Add(localFile);
        _db.FileAttachments.Add(new() { TenantId = TenantId, FileRecordId = localFile.Id, KnowledgeId = item.Id, CommentId = comment.Id });
        await _db.SaveChangesAsync();
        var digest = Convert.ToHexStringLower(SHA256.HashData("data"u8));
        _storage.DownloadAsync(TenantId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
            ((Stream)new MemoryStream("data"u8.ToArray()), "text/plain", "proof.txt"));
        _storage.UploadAsync(TenantId, Arg.Any<Guid>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => { c.Arg<Stream>().CopyTo(Stream.Null); return "stored"; });
        _handler.ResponseFactory = req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/manifest"))
                return Json(ManifestWith(RemoteFileId,4).Replace("\"fileName\":", $"\"attachments\":[{{\"knowledgeId\":\"{remoteItem}\",\"commentId\":\"{comment.Id}\"}}],\"contentHash\":\"{digest}\",\"fileName\":"));
            if (req.Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = new ByteArrayContent("data"u8.ToArray()) };
            var parts = ((MultipartFormDataContent)req.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal("4", parts["sizeBytes"].ReadAsStringAsync().Result);
            Assert.Equal(digest, parts["sha256"].ReadAsStringAsync().Result);
            var association = JsonDocument.Parse(parts["attachments"].ReadAsStringAsync().Result).RootElement[0];
            Assert.Equal(remoteItem,association.GetProperty("knowledgeId").GetGuid());
            Assert.Equal(comment.Id,association.GetProperty("commentId").GetGuid());
            return Json(JsonSerializer.Serialize(new { success = true, fileRecordId = localFile.Id, sizeBytes = 4, sha256 = digest, matched = false }));
        };
        var result = await Build().service.SyncFilesAsync(link, direction: direction);
        Assert.True(result.Success,string.Join(" | ",result.Errors));
        Assert.Equal(direction == SyncDirection.PullOnly ? 1 : 0,result.Downloaded);
        Assert.Equal(direction == SyncDirection.PushOnly ? 1 : 0,result.Uploaded);
        Assert.Equal(2,_handler.Requests.Count);
        if (direction == SyncDirection.PullOnly)
            Assert.True(await _db.FileAttachments.AnyAsync(a => a.FileRecordId == RemoteFileId && a.KnowledgeId == item.Id && a.CommentId == comment.Id));
    }

    [Fact]
    public async Task ExistingOwnerAndDifferentPhysicalDigestReportsImmutableConflictWithoutWriting()
    {
        var link = SeedConnectionLink();
        var item = new Knowledge { TenantId = TenantId };
        _db.KnowledgeItems.Add(item);
        _db.KnowledgeVaults.Add(new() { KnowledgeId = item.Id, VaultId = LocalVaultId, TenantId = TenantId });
        _db.FileRecords.Add(new() { Id = RemoteFileId, TenantId = TenantId, FileName = "file", SizeBytes = 4 });
        _db.FileAttachments.Add(new() { KnowledgeId = item.Id, FileRecordId = RemoteFileId, TenantId = TenantId });
        await _db.SaveChangesAsync();
        _storage.DownloadAsync(TenantId,RemoteFileId,Arg.Any<CancellationToken>()).Returns(_ => ((Stream)new MemoryStream("data"u8.ToArray()),"text/plain","file"));
        _handler.ResponseFactory = _ => Json(ManifestWith(RemoteFileId,4).Replace("\"fileName\":",$"\"contentHash\":\"{Convert.ToHexStringLower(SHA256.HashData("diff"u8))}\",\"fileName\":"));
        var result = await Build().service.SyncFilesAsync(link);
        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Contains(RemoteFileId.ToString()) && error.Contains("different", StringComparison.OrdinalIgnoreCase));
        Assert.Single(_handler.Requests);
        Assert.Equal(0,result.Uploaded + result.Downloaded);
    }

    [Fact]
    public async Task PushRepairsAnExistingRemoteMetadataRowWithMissingBytes()
    {
        var link = SeedConnectionLink();
        var item = new Knowledge { TenantId = TenantId };
        _db.KnowledgeItems.Add(item);
        _db.KnowledgeVaults.Add(new() { KnowledgeId = item.Id, VaultId = LocalVaultId, TenantId = TenantId });
        _db.FileRecords.Add(new() { Id = RemoteFileId, TenantId = TenantId, FileName = "source.txt", SizeBytes = 4 });
        _db.FileAttachments.Add(new() { FileRecordId = RemoteFileId, TenantId = TenantId, KnowledgeId = item.Id });
        await _db.SaveChangesAsync();
        _storage.DownloadAsync(TenantId, RemoteFileId, Arg.Any<CancellationToken>()).Returns(_ =>
            ((Stream)new MemoryStream("data"u8.ToArray()), "text/plain", "source.txt"));
        _handler.ResponseFactory = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/manifest")) return Json(ManifestWith(RemoteFileId, 4));
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.NotFound);
            return Json(JsonSerializer.Serialize(new { success = true, fileRecordId = RemoteFileId, sizeBytes = 4,
                sha256 = Convert.ToHexStringLower(SHA256.HashData("data"u8)) }));
        };
        var result = await Build().service.SyncFilesAsync(link, direction: SyncDirection.PushOnly);
        Assert.True(result.Success, string.Join(" | ",result.Errors));
        Assert.Equal(1,result.Uploaded);
    }

    [Theory]
    [InlineData("{\"success\":true,\"data\":{}}")]
    [InlineData("{\"success\":true,\"data\":{\"files\":[],\"nextCursor\":\"remaining\"}}")]
    [InlineData("{\"success\":true,\"data\":{\"files\":[{\"fileRecordId\":\"c1428038-bfde-4e97-9763-a302dd3988e4\",\"sizeBytes\":4}]}}")]
    public async Task IncompleteManifestCannotReportSuccess(string body)
    {
        var link = SeedConnectionLink();
        _handler.ResponseFactory = _ => Json(body);
        Assert.False((await Build().service.SyncFilesAsync(link)).Success);
    }

    // ------------------------------------------------------------------ handler

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage>? ResponseFactory { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(ResponseFactory?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
