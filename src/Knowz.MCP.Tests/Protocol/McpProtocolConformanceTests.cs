using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;
using static Knowz.MCP.Tests.Protocol.McpProtocolTestHost;

namespace Knowz.MCP.Tests.Protocol;

/// <summary>
/// Wire-level conformance of <c>POST /mcp</c> (spec MCP_Protocol_2026_07_28). Every protocol revision a
/// deployed client may speak is exercised: the handshake revisions 2024-11-05 .. 2025-11-25 (initialize +
/// app session id) and the stateless 2026-07-28 revision (per-request _meta, server/discover,
/// Mcp-Method / Mcp-Name, resultType, cache hints).
/// </summary>
public class McpProtocolConformanceTests : IClassFixture<McpProtocolTestHost>
{
    public static readonly TheoryData<string> HandshakeVersions = new() { "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25" };

    private readonly McpProtocolTestHost _host;

    public McpProtocolConformanceTests(McpProtocolTestHost host) => _host = host;

    // ------------------------------------------------------------------
    // Handshake revisions (backward compatibility)
    // ------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(HandshakeVersions))]
    public async Task HandshakeClient_InitializeListAndCall_Work(string version)
    {
        using var http = _host.CreateMcpClient();
        // Clients send MCP-Protocol-Version only from 2025-06-18 on.
        var versionHeader = string.CompareOrdinal(version, "2025-06-18") >= 0 ? version : null;

        using var init = await http.SendAsync(Post("initialize", new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "legacy", ["version"] = "1" },
        }, id: 1));
        init.StatusCode.Should().Be(HttpStatusCode.OK);
        var initResult = (await ReadMessageAsync(init))!["result"]!;
        initResult["protocolVersion"]!.GetValue<string>().Should().Be(version);
        initResult["serverInfo"]!["name"]!.GetValue<string>().Should().Be("knowz-mcp");
        var sessionId = init.Headers.GetValues("Mcp-Session-Id").Single();
        sessionId.Should().NotBeNullOrWhiteSpace("handshake clients keep using the app session id");

        using var initialized = await http.SendAsync(Post("notifications/initialized", null, protocolVersion: versionHeader, sessionId: sessionId));
        initialized.StatusCode.Should().Be(HttpStatusCode.Accepted);

        using var list = await http.SendAsync(Post("tools/list", new JsonObject(), id: 2, protocolVersion: versionHeader, sessionId: sessionId));
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var tools = (await ReadMessageAsync(list))!["result"]!["tools"]!.AsArray();
        tools.Should().Contain(t => t!["name"]!.GetValue<string>() == "search_knowledge");

        using var call = await http.SendAsync(Post("tools/call", new JsonObject
        {
            ["name"] = "search_knowledge",
            ["arguments"] = new JsonObject { ["query"] = "hello" },
        }, id: 3, protocolVersion: versionHeader, sessionId: sessionId));
        call.StatusCode.Should().Be(HttpStatusCode.OK);
        var callResult = (await ReadMessageAsync(call))!["result"]!;
        callResult["isError"]?.GetValue<bool>().Should().NotBe(true);
        callResult["content"]![0]!["text"]!.GetValue<string>().Should().Contain("search_knowledge");
    }

    [Fact]
    public async Task HandshakeClient_SessionOnlyAuth_StillAuthenticates()
    {
        using var http = _host.CreateMcpClient();
        using var init = await http.SendAsync(Post("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "legacy", ["version"] = "1" },
        }, id: 1));
        var sessionId = init.Headers.GetValues("Mcp-Session-Id").Single();

        // No Authorization header: the app session id alone resolves the API key (existing behavior).
        using var list = await http.SendAsync(Post("tools/list", new JsonObject(), id: 2, protocolVersion: "2025-06-18", sessionId: sessionId, authenticate: false));
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadMessageAsync(list))!["result"]!["tools"]!.AsArray().Should().NotBeEmpty();
    }

    [Fact]
    public async Task HandshakeClient_ConcurrentRequestsOnOneSession_DoNotFail()
    {
        using var http = _host.CreateMcpClient();
        using var init = await http.SendAsync(Post("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "legacy", ["version"] = "1" },
        }, id: 1));
        var sessionId = init.Headers.GetValues("Mcp-Session-Id").Single();

        _host.Backend.ResetEntered();
        _host.Backend.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // A long-running tool call holds the session open on this copy...
            var slow = http.SendAsync(Post("tools/call", new JsonObject
            {
                ["name"] = "search_knowledge",
                ["arguments"] = new JsonObject { ["query"] = "slow" },
            }, id: 2, protocolVersion: "2025-11-25", sessionId: sessionId));
            await _host.Backend.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // ...while the client sends another request with the same session id.
            using var concurrent = await http.SendAsync(Post("tools/list", new JsonObject(), id: 3, protocolVersion: "2025-11-25", sessionId: sessionId));
            concurrent.StatusCode.Should().Be(HttpStatusCode.OK,
                "the stateless SDK rejects any Mcp-Session-Id header, so the app session id must never reach it");

            _host.Backend.Gate.SetResult();
            using var slowResponse = await slow;
            slowResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            _host.Backend.Gate?.TrySetResult();
            _host.Backend.Gate = null;
        }
    }

    // ------------------------------------------------------------------
    // 2026-07-28 (stateless)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Stateless_ServerDiscover_AdvertisesVersionsCapabilitiesAndCacheHints()
    {
        using var http = _host.CreateMcpClient();
        using var response = await http.SendAsync(Post2026("server/discover"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await ReadMessageAsync(response))!["result"]!;
        result["resultType"]!.GetValue<string>().Should().Be("complete");
        result["supportedVersions"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Contain("2026-07-28");
        result["capabilities"]!["tools"].Should().NotBeNull();
        result["ttlMs"].Should().NotBeNull();
        result["cacheScope"]!.GetValue<string>().Should().Be("private");
        result["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]!.GetValue<string>().Should().Be("knowz-mcp");
    }

    [Fact]
    public async Task Stateless_ToolsList_IsCacheablePrivateAndDeterministic()
    {
        using var http = _host.CreateMcpClient();
        using var first = await http.SendAsync(Post2026("tools/list"));
        using var second = await http.SendAsync(Post2026("tools/list"));

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var a = (await ReadMessageAsync(first))!["result"]!;
        var b = (await ReadMessageAsync(second))!["result"]!;

        a["resultType"]!.GetValue<string>().Should().Be("complete");
        a["cacheScope"]!.GetValue<string>().Should().Be("private",
            "tools/list sits behind per-user auth, so shared intermediaries must not reuse it");
        a["ttlMs"]!.GetValue<long>().Should().Be(Knowz.MCP.Config.McpProtocolSetup.DefaultToolsListTtlMs,
            "the tool surface is fixed per deployment, so clients may cache it instead of re-listing every turn");

        var namesA = a["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        var namesB = b["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        namesA.Should().NotBeEmpty().And.Equal(namesB);
        namesA.Should().BeInAscendingOrder(StringComparer.Ordinal, "a stable order keeps client and LLM prompt caches warm");
    }

    [Fact]
    public async Task Stateless_ToolsCall_ReachesBackend()
    {
        using var http = _host.CreateMcpClient();
        using var response = await http.SendAsync(Post2026("tools/call", new JsonObject
        {
            ["name"] = "search_knowledge",
            ["arguments"] = new JsonObject { ["query"] = "stateless" },
        }, name: "search_knowledge"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await ReadMessageAsync(response))!["result"]!;
        result["resultType"]!.GetValue<string>().Should().Be("complete");
        result["content"]![0]!["text"]!.GetValue<string>().Should().Contain("search_knowledge");
        _host.Backend.Calls.Should().Contain(c => c.Tool == "search_knowledge" && (string)c.Args["query"] == "stateless");
    }

    [Fact]
    public async Task Stateless_UploadFile_CarriesLargeBase64PayloadIntact()
    {
        var bytes = new byte[2 * 1024 * 1024];
        new Random(7).NextBytes(bytes);
        var base64 = Convert.ToBase64String(bytes);

        using var http = _host.CreateMcpClient();
        using var response = await http.SendAsync(Post2026("tools/call", new JsonObject
        {
            ["name"] = "upload_file",
            ["arguments"] = new JsonObject
            {
                ["fileName"] = "blob.bin",
                ["contentBase64"] = base64,
                ["target"] = "standalone",
            },
        }, name: "upload_file"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadMessageAsync(response))!["result"]!["resultType"]!.GetValue<string>().Should().Be("complete");
        _host.Backend.Calls.Should().Contain(c => c.Tool == "upload_file" && (string)c.Args["contentBase64"] == base64);
    }

    [Fact]
    public async Task Stateless_Requests_DoNotMintAppSessions()
    {
        using var http = _host.CreateMcpClient();
        var writesBefore = _host.SessionStore.Writes;

        for (var i = 0; i < 5; i++)
        {
            using var response = await http.SendAsync(Post2026("tools/list", id: i + 1));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.Contains("Mcp-Session-Id").Should().BeFalse("2026-07-28 removed Mcp-Session-Id");
            response.Headers.TryGetValues("Set-Cookie", out var cookies);
            (cookies ?? []).Should().NotContain(c => c.StartsWith("mcp_session=", StringComparison.Ordinal));
        }

        _host.SessionStore.Writes.Should().Be(writesBefore,
            "a stateless client re-sends its bearer token, so a 30-day session key per request is pure churn");
    }

    [Fact]
    public async Task Stateless_MissingMcpMethodHeader_IsRejected()
    {
        using var http = _host.CreateMcpClient();
        var @params = new JsonObject { ["_meta"] = Meta2026() };
        using var response = await http.SendAsync(Post("tools/list", @params, id: 1, protocolVersion: "2026-07-28"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadMessageAsync(response))!["error"]!["code"]!.GetValue<int>().Should().Be(-32020);
    }

    [Fact]
    public async Task Stateless_McpNameHeaderMismatch_IsRejected()
    {
        using var http = _host.CreateMcpClient();
        var @params = new JsonObject
        {
            ["name"] = "search_knowledge",
            ["arguments"] = new JsonObject { ["query"] = "x" },
            ["_meta"] = Meta2026(),
        };
        using var response = await http.SendAsync(Post("tools/call", @params, id: 1, protocolVersion: "2026-07-28",
            mcpMethodHeader: "tools/call", mcpNameHeader: "delete_knowledge"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadMessageAsync(response))!["error"]!["code"]!.GetValue<int>().Should().Be(-32020);
    }

    [Theory]
    [InlineData("initialize")]
    [InlineData("ping")]
    [InlineData("logging/setLevel")]
    public async Task Stateless_RemovedMethods_AreMethodNotFound(string method)
    {
        using var http = _host.CreateMcpClient();
        using var response = await http.SendAsync(Post2026(method));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadMessageAsync(response))!["error"]!["code"]!.GetValue<int>().Should().Be(-32601);
    }

    [Fact]
    public async Task UnsupportedProtocolVersion_ReturnsSupportedList()
    {
        using var http = _host.CreateMcpClient();
        var @params = new JsonObject { ["_meta"] = Meta2026("2099-01-01") };
        using var response = await http.SendAsync(Post("tools/list", @params, id: 1, protocolVersion: "2099-01-01", mcpMethodHeader: "tools/list"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = (await ReadMessageAsync(response))!["error"]!;
        error["code"]!.GetValue<int>().Should().Be(-32022);
        // A stateless server steers a 2026-capable client to the per-request-metadata revisions (SDK
        // behaviour); handshake-only clients never reach this path because they send initialize instead.
        var supported = error["data"]!["supported"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
        supported.Should().Contain("2026-07-28");
    }

    [Fact]
    public async Task Stateless_Unauthenticated_GetsOAuthChallenge()
    {
        using var http = _host.CreateMcpClient();
        var request = Post2026("tools/list");
        request.Headers.Authorization = null;
        using var response = await http.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Contain("resource_metadata=");
    }

    [Fact]
    public async Task HandshakeClient_ExpiredSession_401NamesTheSession()
    {
        using var http = _host.CreateMcpClient();
        // A session id the store does not know (expired / lost), no credentials.
        using var response = await http.SendAsync(Post("tools/list", new JsonObject(), id: 1, protocolVersion: "2025-06-18",
            sessionId: Guid.NewGuid().ToString(), authenticate: false));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Contain("resource_metadata=");
        (await response.Content.ReadAsStringAsync()).Should().Contain("MCP session was found",
            "the 401 diagnostic must still see the session header (it is stripped only after auth succeeds)");
    }

    [Fact]
    public async Task Stateless_GetEndpoint_IsMethodNotAllowed()
    {
        using var http = _host.CreateMcpClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2026-07-28");
        using var response = await http.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed,
            "2026-07-28 replaced the GET stream with subscriptions/listen");
    }
}
