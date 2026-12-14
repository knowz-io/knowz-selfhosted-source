using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Endpoints;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Embeddings;

namespace Knowz.SelfHosted.Tests;

public sealed class SelfHostedAmendTruncationTests : IAsyncDisposable
{
    private WebApplication? _app;

    [Fact]
    public async Task PostAmendEndpoint_WhenAmendmentTruncates_Returns422AndPreservesOriginalContent()
    {
        var tenantId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var tenant = Substitute.For<ITenantProvider>();
        tenant.TenantId.Returns(tenantId);

        var dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"SelfHostedAmend_{Guid.NewGuid():N}")
            .Options;
        await using var db = new SelfHostedDbContext(dbOptions, tenant, new FixedActor(actorId));
        var itemId = Guid.NewGuid();
        const string originalContent = "Preserved original document.\n\n[TAGS]\nkeep-me";
        db.KnowledgeItems.Add(new Knowledge
        {
            Id = itemId,
            TenantId = tenantId,
            CreatedByUserId = actorId,
            Title = "Large Note",
            Content = originalContent,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var amendmentService = Substitute.For<IContentAmendmentService>();
        amendmentService.ApplyContentUpdateAsync(originalContent, "Add section", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(new InvalidOperationException(
                "AMEND_OUTPUT_TRUNCATED: Amended output hit model token limit. Original content preserved.")));

        var knowledgeService = new KnowledgeService(
            new SelfHostedRepository<Knowledge>(db),
            new SelfHostedRepository<Tag>(db),
            db,
            Substitute.For<ISearchService>(),
            Substitute.For<IOpenAIService>(),
            Substitute.For<ISelfHostedChunkingService>(),
            tenant,
            NullLogger<KnowledgeService>.Instance,
            new EnrichmentOutboxWriter(db, Channel.CreateUnbounded<EnrichmentWorkItem>(), NullLogger<EnrichmentOutboxWriter>.Instance));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(tenant);
        builder.Services.AddSingleton(knowledgeService);
        builder.Services.AddSingleton<IVaultAccessService>(new VaultAccessService(db));
        builder.Services.AddSingleton(amendmentService);
        builder.Services.AddSingleton<FileStorageService>(_ => throw new InvalidOperationException("Unused"));
        builder.Services.AddSingleton<VaultService>(_ => throw new InvalidOperationException("Unused"));
        builder.Services.AddSingleton<IEnrichmentOutboxWriter>(_ => throw new InvalidOperationException("Unused"));
        _app = builder.Build();
        _app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, actorId.ToString()),
                new Claim("tenantId", tenantId.ToString()),
                new Claim(ClaimTypes.Role, "Admin")
            ], "test"));
            await next();
        });
        _app.MapKnowledgeEndpoints();
        await _app.StartAsync();

        using var client = _app.GetTestClient();
        using var response = await client.PostAsJsonAsync($"/api/v1/knowledge/{itemId}/amend", new { instruction = "Add section" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("AMEND_OUTPUT_TRUNCATED", payload.GetProperty("error").GetString()!);

        var persisted = await db.KnowledgeItems.AsNoTracking().SingleAsync(k => k.Id == itemId);
        Assert.Equal(originalContent, persisted.Content);
    }

    [Fact]
    public async Task AzureOpenAIService_ApplyContentUpdate_WhenFinishReasonIsLength_ThrowsTruncationError()
    {
        var handler = new RecordingHttpHandler("""
            {
              "id": "chatcmpl-test",
              "object": "chat.completion",
              "created": 1700000000,
              "model": "gpt-4o",
              "choices": [
                {
                  "index": 0,
                  "message": { "role": "assistant", "content": "cut off mid-sent" },
                  "finish_reason": "length"
                }
              ],
              "usage": { "prompt_tokens": 200, "completion_tokens": 16384, "total_tokens": 16584 }
            }
            """);

        using var httpClient = new HttpClient(handler);
        var svc = CreateTestAzureOpenAIService(httpClient, "gpt-4o");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => svc.ApplyContentUpdateAsync("Original body", "Update body"));

        Assert.Contains("AMEND_OUTPUT_TRUNCATED", ex.Message);
        Assert.Single(handler.RequestBodies);
        using var reqJson = JsonDocument.Parse(handler.RequestBodies[0]);
        var requestedMax = reqJson.RootElement.TryGetProperty("max_completion_tokens", out var mct)
            ? mct.GetInt32()
            : reqJson.RootElement.GetProperty("max_tokens").GetInt32();
        Assert.True(requestedMax > 4000, $"Expected >4000 max tokens, got {requestedMax}");
    }

    [Fact]
    public async Task AzureOpenAIService_ApplyContentUpdate_OnLargeDocument_UsesTargetedPatchMode()
    {
        var filler = string.Join("\n", Enumerable.Range(1, 250).Select(i => $"- Line {i:D3}: untouched history."));
        var original = $"# Header\n\n{filler}\n\n## End\n- Last bullet\n\n[TAGS]\nkeep-tags";
        Assert.True(original.Length >= 6_000);

        var patchJson = """{"mode":"patch","edits":[{"op":"insert_after","anchor":"- Last bullet","text":"\n- Appended via patch"}]}""";
        var responseJson = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-patch",
            @object = "chat.completion",
            created = 1700000000,
            model = "gpt-4o",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = patchJson },
                    finish_reason = "stop"
                }
            },
            usage = new { prompt_tokens = 2000, completion_tokens = 60, total_tokens = 2060 }
        });

        var handler = new RecordingHttpHandler(responseJson);
        using var httpClient = new HttpClient(handler);
        var svc = CreateTestAzureOpenAIService(httpClient, "gpt-4o");

        var updated = await svc.ApplyContentUpdateAsync(original, "Append a bullet");

        Assert.Single(handler.RequestBodies);
        Assert.Contains("- Appended via patch", updated);
        Assert.EndsWith("[TAGS]\nkeep-tags", updated);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
        {
            await _app.DisposeAsync();
        }
    }

    private static TestAzureOpenAIService CreateTestAzureOpenAIService(HttpClient httpClient, string deployment)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("https://selfhosted-test.invalid/v1"),
            Transport = new HttpClientPipelineTransport(httpClient)
        };
        var client = new OpenAIClient(new ApiKeyCredential("test-key"), options);
        var config = new ConfigurationBuilder().Build();
        return new TestAzureOpenAIService(
            client.GetChatClient(deployment),
            client.GetEmbeddingClient("text-embedding-3-small"),
            deployment,
            "text-embedding-3-small",
            config);
    }

    private sealed class FixedActor(Guid id) : IPortableActorProvider
    {
        public Guid? ActorId => id;
    }

    private sealed class TestAzureOpenAIService(
        ChatClient chatClient,
        EmbeddingClient embeddingClient,
        string chatDeployment,
        string embeddingDeployment,
        IConfiguration configuration)
        : AzureOpenAIService(chatClient, embeddingClient, chatDeployment, embeddingDeployment, configuration, NullLogger<AzureOpenAIService>.Instance);

    private sealed class RecordingHttpHandler(params string[] responseBodies) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responseBodies);
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            RequestBodies.Add(body);

            var responseBody = _responses.Count > 0
                ? _responses.Dequeue()
                : throw new InvalidOperationException("No canned response left");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
