using FluentAssertions;
using Xunit;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Knowz.MCP.Tests.Protocol;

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
