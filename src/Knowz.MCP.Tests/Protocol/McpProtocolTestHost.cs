using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Knowz.MCP.Services;
using Knowz.MCP.Services.Session;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Knowz.MCP.Tests.Protocol;

/// <summary>
/// Boots the real Knowz.MCP <c>Program</c> in-process (no Redis) with a recording tool
/// backend, so the Streamable HTTP endpoint can be driven exactly as an MCP client would drive it.
/// </summary>
public class McpProtocolTestHost : WebApplicationFactory<Program>
{
#if HOSTED_MCP
    protected virtual string BackendMode => "proxy";
#else
    protected virtual string BackendMode => "selfhosted";
#endif

    public const string ApiKey = "kz_test_protocol_0123456789abcdef";

    public RecordingToolBackend Backend { get; } = new();

    public CountingSessionStore SessionStore { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Knowz:BaseUrl", "http://knowz-api.invalid");
        builder.UseSetting("MCP:BackendMode", BackendMode);
        builder.UseSetting("Redis:ConnectionString", "");
        builder.UseSetting("ConnectionStrings:Redis", "");
        builder.UseSetting("Sentry:Dsn", "");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IToolBackend>();
            services.AddSingleton<IToolBackend>(Backend);
            services.RemoveAll<IMcpSessionStore>();
            services.AddSingleton<IMcpSessionStore>(SessionStore);
        });
    }

    public HttpClient CreateMcpClient()
    {
        var client = CreateDefaultClient();
        client.BaseAddress = new Uri("https://localhost/");
        return client;
    }

    // ---- Raw JSON-RPC helpers ----

    public static JsonObject Meta2026(string? protocolVersion = "2026-07-28") => new()
    {
        ["io.modelcontextprotocol/protocolVersion"] = protocolVersion,
        ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
        ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "conformance-test", ["version"] = "1.0.0" },
    };

    public static HttpRequestMessage Post(
        string method,
        JsonObject? @params,
        object? id = null,
        string? protocolVersion = null,
        string? mcpMethodHeader = null,
        string? mcpNameHeader = null,
        string? sessionId = null,
        bool authenticate = true)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (id is not null) body["id"] = JsonValue.Create(id);
        if (@params is not null) body["params"] = @params;

        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (authenticate) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        if (protocolVersion is not null) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion);
        if (mcpMethodHeader is not null) request.Headers.TryAddWithoutValidation("Mcp-Method", mcpMethodHeader);
        if (mcpNameHeader is not null) request.Headers.TryAddWithoutValidation("Mcp-Name", mcpNameHeader);
        if (sessionId is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        return request;
    }

    /// <summary>A fully-formed 2026-07-28 request: version header, standard headers and per-request _meta.</summary>
    public static HttpRequestMessage Post2026(string method, JsonObject? @params = null, object? id = null, string? name = null)
    {
        @params ??= new JsonObject();
        @params["_meta"] = Meta2026();
        return Post(method, @params, id ?? 1, protocolVersion: "2026-07-28", mcpMethodHeader: method, mcpNameHeader: name);
    }

    /// <summary>Reads the single JSON-RPC message from a JSON or SSE response body.</summary>
    public static async Task<JsonObject?> ReadMessageAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            JsonObject? last = null;
            foreach (var line in text.Split('\n'))
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                var node = JsonNode.Parse(data) as JsonObject;
                // Skip notifications (no id) so the caller gets the response.
                if (node?["id"] is not null) last = node;
            }
            return last;
        }
        return JsonNode.Parse(text) as JsonObject;
    }
}

/// <summary>The same binary in self-hosted mode (tool visibility filtered at startup).</summary>
public sealed class SelfHostedMcpProtocolTestHost : McpProtocolTestHost
{
    protected override string BackendMode => "selfhosted";
}

/// <summary>Records every backend call; an optional gate lets a test hold a tool call open.</summary>
public sealed class RecordingToolBackend : IToolBackend
{
    public ConcurrentQueue<(string Tool, Dictionary<string, object> Args)> Calls { get; } = new();

    public TaskCompletionSource? Gate { get; set; }

    public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ResetEntered() => Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<string> ExecuteToolAsync(string toolName, Dictionary<string, object> arguments, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue((toolName, arguments));
        Entered.TrySetResult();
        if (Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
        return JsonSerializer.Serialize(new { ok = true, tool = toolName, argCount = arguments.Count });
    }
}

/// <summary>In-memory session store that counts writes, so tests can assert no per-request session churn.</summary>
public sealed class CountingSessionStore : IMcpSessionStore
{
    private readonly ConcurrentDictionary<string, string> _keys = new();
    private readonly ConcurrentDictionary<string, string> _opaqueTokens = new();
    private int _writes;

    public int Writes => Volatile.Read(ref _writes);

    public int Count => _keys.Count;

    public void StoreApiKey(string sessionId, string apiKey)
    {
        Interlocked.Increment(ref _writes);
        _keys[sessionId] = apiKey;
    }

    public string? GetApiKey(string sessionId) => _keys.TryGetValue(sessionId, out var key) ? key : null;

    public void StoreOpaqueAccessToken(string accessToken, string apiKey)
    {
        Interlocked.Increment(ref _writes);
        _opaqueTokens[accessToken] = apiKey;
    }

    public string? GetOpaqueAccessTokenApiKey(string accessToken) => _opaqueTokens.TryGetValue(accessToken, out var key) ? key : null;

    public void RemoveOpaqueAccessToken(string accessToken) => _opaqueTokens.TryRemove(accessToken, out _);

    public void RemoveSession(string sessionId) => _keys.TryRemove(sessionId, out _);

    public void CleanupExpiredSessions() { }

    public TimeSpan SessionTimeout => TimeSpan.FromDays(30);
}
