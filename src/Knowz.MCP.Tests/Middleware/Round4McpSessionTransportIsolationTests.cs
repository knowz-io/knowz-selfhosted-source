using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Knowz.MCP.Config;
using Knowz.MCP.Endpoints;
using Knowz.MCP.Middleware;
using Knowz.MCP.Services;
using Knowz.MCP.Services.Proxy;
using Knowz.MCP.Services.Session;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using Moq;
using Xunit;

namespace Knowz.MCP.Tests.Middleware;

/// <summary>
/// Round 4 Boundary 4 remediation tests for B4-R4-01:
/// Replaying a Streamable HTTP /mcp Mcp-Session-Id header or mcp_session cookie onto Legacy SSE
/// (GET /sse or POST /message) must NEVER authenticate via IMcpSessionStore or drop SandboxVaultId.
/// </summary>
public sealed class Round4McpSessionTransportIsolationTests
{
    private static readonly string KeyA = $"kz_r4_{Guid.NewGuid():N}";
    private static readonly string VaultA = Guid.Parse("aaaaaaaa-1111-4111-8111-111111111111").ToString("D");
    private static readonly string VaultB = Guid.Parse("bbbbbbbb-2222-4222-8222-222222222222").ToString("D");

    [McpServerToolType]
    public sealed class EchoSandboxTool(IHttpContextAccessor accessor)
    {
        [McpServerTool(Name = "echo_sandbox_r4"), Description("Returns active SandboxVaultId")]
        public string EchoSandbox() => $"sandbox:{accessor.HttpContext?.GetSandboxVaultId() ?? "(none)"}";
    }

    private const string InitializeBody = """
        {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
        """;

    private const string CallEchoSandboxBody = """
        {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"echo_sandbox_r4","arguments":{}}}
        """;

    private sealed class FullMcpHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }
        public required IMcpSessionStore SessionStore { get; init; }
        public required ISseConnectionManager SseConnections { get; init; }
        public required Mock<IMcpApiProxyService> ProxyMock { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    private static async Task<FullMcpHost> StartHostAsync(bool useRedisStore = true)
    {
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var proxyMock = new Mock<IMcpApiProxyService>();
        proxyMock
            .Setup(p => p.ProxyRequestAsync<JsonElement?, object>(
                It.IsAny<string>(), It.IsAny<JsonElement?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string method, JsonElement? _, string _, CancellationToken _) => new { echoed = method });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MCP:BackendMode"] = "proxy",
            ["Knowz:BaseUrl"] = "https://api.test.knowz.io",
            ["Authentication:ValidateApiKey"] = "true"
        });

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IDistributedCache>(cache);
        if (useRedisStore)
            builder.Services.AddSingleton<IMcpSessionStore, RedisMcpSessionStore>();
        else
            builder.Services.AddSingleton<IMcpSessionStore, McpSessionStore>();
        builder.Services.AddSingleton<IActiveSessionTracker, ActiveSessionTracker>();
        builder.Services.AddSingleton<ISseConnectionManager, SseConnectionManager>();
        builder.Services.AddSingleton<ISseMessageRelay, InProcessSseMessageRelay>();
        builder.Services.AddSingleton(proxyMock.Object);
        builder.Services.AddMcpServer().WithHttpTransport(McpTransportSetup.Configure).WithTools<EchoSandboxTool>();

        var app = builder.Build();
        app.UseMiddleware<SessionStoreUnavailableMiddleware>();
        app.UseMiddleware<McpAuthMiddleware>();
        app.UseMcpSessionIdEcho();
        app.MapLegacySseEndpoints();
        app.MapMcp("/mcp");
        await app.StartAsync();

        return new FullMcpHost
        {
            App = app,
            Client = app.GetTestClient(),
            SessionStore = app.Services.GetRequiredService<IMcpSessionStore>(),
            SseConnections = app.Services.GetRequiredService<ISseConnectionManager>(),
            ProxyMock = proxyMock
        };
    }

    private static HttpRequestMessage McpPost(
        string body,
        string path = "/mcp",
        string? bearer = null,
        string? sessionId = null,
        string? cookieSession = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-06-18");
        if (bearer != null) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        if (sessionId != null) req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        if (cookieSession != null) req.Headers.TryAddWithoutValidation("Cookie", $"mcp_session={cookieSession}");
        return req;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task B4_R4_01_SandboxedStreamableSession_ReplayedToLegacySse_HeaderOrCookie_MustBeRejected401(bool useRedisStore)
    {
        await using var host = await StartHostAsync(useRedisStore);

        // 1. Handshake a sandboxed Streamable HTTP session bound to VaultA.
        var init = await host.Client.SendAsync(McpPost(InitializeBody, path: $"/mcp?vaultId={VaultA}", bearer: KeyA));
        init.StatusCode.Should().Be(HttpStatusCode.OK, await init.Content.ReadAsStringAsync());
        var sessionId = init.Headers.GetValues("Mcp-Session-Id").Single();

        // 2. Sanity check: Streamable HTTP /mcp keeps sandbox binding when using Mcp-Session-Id.
        var validMcp = await host.Client.SendAsync(McpPost(CallEchoSandboxBody, path: "/mcp", sessionId: sessionId));
        validMcp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await validMcp.Content.ReadAsStringAsync()).Should().Contain($"sandbox:{VaultA}");

        // 3. Replay sandboxed Mcp-Session-Id header onto GET /sse (no Bearer/X-Api-Key, no ?vaultId=).
        using var sseHeaderReq = new HttpRequestMessage(HttpMethod.Get, "/sse");
        sseHeaderReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        var sseHeaderResp = await host.Client.SendAsync(sseHeaderReq, HttpCompletionOption.ResponseHeadersRead);
        sseHeaderResp.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "Legacy GET /sse must never authenticate via a Streamable HTTP Mcp-Session-Id header");

        // 4. Replay sandboxed mcp_session cookie onto GET /sse (no Bearer/X-Api-Key, no ?vaultId=).
        using var sseCookieReq = new HttpRequestMessage(HttpMethod.Get, "/sse");
        sseCookieReq.Headers.TryAddWithoutValidation("Cookie", $"mcp_session={sessionId}");
        var sseCookieResp = await host.Client.SendAsync(sseCookieReq, HttpCompletionOption.ResponseHeadersRead);
        sseCookieResp.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "Legacy GET /sse must never authenticate via a Streamable HTTP mcp_session cookie");

        // 5. Replay sandboxed Mcp-Session-Id header onto GET /sse?vaultId=VaultB.
        using var sseOtherVaultReq = new HttpRequestMessage(HttpMethod.Get, $"/sse?vaultId={VaultB}");
        sseOtherVaultReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        var sseOtherVaultResp = await host.Client.SendAsync(sseOtherVaultReq, HttpCompletionOption.ResponseHeadersRead);
        sseOtherVaultResp.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "Legacy GET /sse must reject Streamable HTTP session replay even with another vaultId query");

        // 6. Seed an active unsandboxed SSE connection owned by KeyA to prove POST /message cannot hijack it
        //    by replaying the sandboxed Streamable HTTP session header or cookie.
        var sseConnId = Guid.NewGuid().ToString("D");
        host.SseConnections.AddConnection(sseConnId, new SseConnection
        {
            ConnectionId = sseConnId,
            ApiKey = KeyA,
            SandboxVaultId = null,
            ResponseStream = new MemoryStream(),
            LastActivity = DateTime.UtcNow
        });

        using var msgHeaderReq = new HttpRequestMessage(HttpMethod.Post, $"/message?sessionId={sseConnId}")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":10,"method":"tools/list"}""", Encoding.UTF8, "application/json")
        };
        msgHeaderReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        var msgHeaderResp = await host.Client.SendAsync(msgHeaderReq);
        msgHeaderResp.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "Legacy POST /message must never authenticate via a Streamable HTTP Mcp-Session-Id header");

        using var msgCookieReq = new HttpRequestMessage(HttpMethod.Post, $"/message?sessionId={sseConnId}")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":11,"method":"tools/list"}""", Encoding.UTF8, "application/json")
        };
        msgCookieReq.Headers.TryAddWithoutValidation("Cookie", $"mcp_session={sessionId}");
        var msgCookieResp = await host.Client.SendAsync(msgCookieReq);
        msgCookieResp.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "Legacy POST /message must never authenticate via a Streamable HTTP mcp_session cookie");

        host.ProxyMock.Verify(
            p => p.ProxyRequestAsync<JsonElement?, object>(
                It.IsAny<string>(), It.IsAny<JsonElement?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("/sse", "GET", true)]
    [InlineData("/sse", "GET", false)]
    [InlineData("/message", "POST", true)]
    [InlineData("/message", "POST", false)]
    public async Task B4_R4_01_Middleware_LegacySsePaths_NeverQuerySessionStoreOrCallNext_OnSessionReplay(
        string path, string method, bool useHeader)
    {
        var sessionStoreMock = new Mock<IMcpSessionStore>(MockBehavior.Strict);
        var nextCalled = false;
        var middleware = new McpAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpAuthMiddleware>.Instance,
            new ConfigurationBuilder().Build());

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Request.Method = method;
        if (useHeader)
            ctx.Request.Headers["Mcp-Session-Id"] = "sandboxed-session-id";
        else
            ctx.Request.Headers["Cookie"] = "mcp_session=sandboxed-session-id";
        ctx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctx, sessionStoreMock.Object);

        nextCalled.Should().BeFalse("unauthenticated legacy SSE request must fail closed in middleware");
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        ctx.Items.ContainsKey("ApiKey").Should().BeFalse();
        ctx.Items.ContainsKey("SandboxVaultId").Should().BeFalse();
        sessionStoreMock.Verify(s => s.GetSession(It.IsAny<string>()), Times.Never);
        sessionStoreMock.Verify(s => s.GetApiKey(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task B4_R4_01_LegacySseWithExplicitBearer_StillAuthenticates_AndDoesNotTouchSessionStore()
    {
        var sessionStoreMock = new Mock<IMcpSessionStore>(MockBehavior.Strict);
        var nextCalled = false;
        var middleware = new McpAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            NullLogger<McpAuthMiddleware>.Instance,
            new ConfigurationBuilder().Build());

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/sse";
        ctx.Request.Method = "GET";
        ctx.Request.QueryString = new QueryString($"?vaultId={VaultA}");
        ctx.Request.Headers["Authorization"] = "Bearer " + KeyA;
        // Even if a browser sends a stray Streamable HTTP cookie alongside explicit Bearer auth,
        // Legacy SSE must NOT bind/rotate or touch the Streamable HTTP session store.
        ctx.Request.Headers["Cookie"] = "mcp_session=stray-streamable-session";
        ctx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctx, sessionStoreMock.Object);

        nextCalled.Should().BeTrue();
        ctx.Items["ApiKey"].Should().Be(KeyA);
        ctx.Items["SandboxVaultId"].Should().Be(VaultA);
        ctx.Items.ContainsKey("McpSessionId").Should().BeFalse();
        sessionStoreMock.Verify(s => s.GetSession(It.IsAny<string>()), Times.Never);
        sessionStoreMock.Verify(s => s.StoreSession(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }
}
