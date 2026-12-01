using FluentAssertions;
using Xunit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Knowz.MCP.Tests.Protocol;

/// <summary>
/// Interop with the official MCP C# client: the default client (prefers 2026-07-28, probes with
/// server/discover) and clients pinned to each handshake revision must all connect, list and call.
/// </summary>
public class McpOfficialClientInteropTests : IClassFixture<McpProtocolTestHost>
{
    private readonly McpProtocolTestHost _host;

    public McpOfficialClientInteropTests(McpProtocolTestHost host) => _host = host;

    private async Task<McpClient> ConnectAsync(string? protocolVersion)
    {
        var http = _host.CreateMcpClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {McpProtocolTestHost.ApiKey}" },
        }, http, ownsHttpClient: true);

        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "knowz-interop", Version = "1.0.0" },
            ProtocolVersion = protocolVersion,
        });
    }

    [Theory]
    [InlineData(null, "2026-07-28")]
    [InlineData("2026-07-28", "2026-07-28")]
    [InlineData("2025-11-25", "2025-11-25")]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2025-03-26", "2025-03-26")]
    public async Task OfficialClient_NegotiatesListsAndCalls(string? requested, string expected)
    {
        await using var client = await ConnectAsync(requested);

        client.NegotiatedProtocolVersion.Should().Be(expected);
        client.ServerInfo!.Name.Should().Be("knowz-mcp");

        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).Should().Contain(["search_knowledge", "create_knowledge", "upload_file", "amend_knowledge_async"]);

        var result = await client.CallToolAsync("search_knowledge", new Dictionary<string, object?> { ["query"] = $"interop {expected}" });
        result.IsError.Should().NotBe(true);
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("search_knowledge");
    }
}

/// <summary>Self-hosted mode serves the same protocol revisions with its filtered tool surface.</summary>
public class SelfHostedMcpOfficialClientInteropTests : IClassFixture<SelfHostedMcpProtocolTestHost>
{
    private readonly SelfHostedMcpProtocolTestHost _host;

    public SelfHostedMcpOfficialClientInteropTests(SelfHostedMcpProtocolTestHost host) => _host = host;

    [Theory]
    [InlineData(null, "2026-07-28")]
    [InlineData("2025-06-18", "2025-06-18")]
    public async Task SelfHosted_OfficialClient_SeesFilteredSurface(string? requested, string expected)
    {
        var http = _host.CreateMcpClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {McpProtocolTestHost.ApiKey}" },
        }, http, ownsHttpClient: true);
        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = requested });

        client.NegotiatedProtocolVersion.Should().Be(expected);
        var names = (await client.ListToolsAsync()).Select(t => t.Name).ToList();
        names.Should().Contain("search_knowledge").And.NotContain(["graph_query", "amend_knowledge_async"]);
    }
}
