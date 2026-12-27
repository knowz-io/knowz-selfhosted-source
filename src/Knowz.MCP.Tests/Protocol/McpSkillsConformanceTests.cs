using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Knowz.MCP.Config;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using Xunit;
using static Knowz.MCP.Tests.Protocol.McpProtocolTestHost;

namespace Knowz.MCP.Tests.Protocol;

public class SelfHostedMcpSkillsConformanceTests : IClassFixture<SelfHostedMcpProtocolTestHost>
{
    private readonly SelfHostedMcpProtocolTestHost _host;

    public SelfHostedMcpSkillsConformanceTests(SelfHostedMcpProtocolTestHost host) => _host = host;

    [Fact]
    public async Task SelfHosted_OfficialClient_ReadsVerifiedSelfHostedSkills()
    {
        var http = _host.CreateMcpClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {ApiKey}" },
        }, http, ownsHttpClient: true);

        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = "2026-07-28" });
        client.ServerCapabilities.SupportsSkills().Should().BeTrue();

        var skills = await client.ListSkillsAsync();
        skills.Select(s => s.Name).Should().Equal("knowz-vault-amend", "knowz-vault-capture", "knowz-vault-research");

        var amend = skills.Single(s => s.Name == "knowz-vault-amend");
        var text = (await client.ReadSkillResourceAsync(amend, amend.Uri))
            .Contents.OfType<TextResourceContents>().Single().Text;
        text.Should().Contain("amend_knowledge");
        text.Should().NotContain("amend_knowledge_async");
    }
}
