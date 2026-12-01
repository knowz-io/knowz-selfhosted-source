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

/// <summary>
/// Protocol-revision conformance for SEP-2640 Skills over MCP (spec MCP_SkillsExtension)
/// verifying handshake revisions omit 2026-07-28 cache hints and official client interop works
/// across both hosted and self-hosted hosts.
/// </summary>
public class McpSkillsConformanceTests : IClassFixture<McpProtocolTestHost>
{
    private readonly McpProtocolTestHost _host;

    public McpSkillsConformanceTests(McpProtocolTestHost host) => _host = host;

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2025-06-18")]
    public async Task HandshakeClient_SkillsList_Omits2026CacheHintsAndServesVerifiedResources(string version)
    {
        using var http = _host.CreateMcpClient();

        using var init = await http.SendAsync(Post("initialize", new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "legacy-skills", ["version"] = "1" },
        }, id: 1));
        init.StatusCode.Should().Be(HttpStatusCode.OK);
        var initResult = (await ReadMessageAsync(init))!["result"]!;
        initResult["capabilities"]!["extensions"]!["io.modelcontextprotocol/skills"].Should().NotBeNull();
        var sessionId = init.Headers.GetValues("Mcp-Session-Id").Single();

        using var list = await http.SendAsync(Post("skills/list", new JsonObject(), id: 2, protocolVersion: version, sessionId: sessionId));
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var listResult = (await ReadMessageAsync(list))!["result"]!;
        listResult["ttlMs"].Should().BeNull("handshake revisions do not define 2026-07-28 cache hints");
        listResult["cacheScope"].Should().BeNull("handshake revisions do not define 2026-07-28 cache hints");
        listResult["skills"]!.AsArray().Select(s => s!["uri"]!.GetValue<string>())
            .Should().Equal(
                "skill://knowz-vault-amend/SKILL.md",
                "skill://knowz-vault-capture/SKILL.md",
                "skill://knowz-vault-research/SKILL.md");

        using var read = await http.SendAsync(Post("resources/read", new JsonObject
        {
            ["uri"] = "skill://knowz-vault-capture/SKILL.md",
        }, id: 3, protocolVersion: version, sessionId: sessionId));
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var contents = (await ReadMessageAsync(read))!["result"]!["contents"]!.AsArray();
        contents[0]!["text"]!.GetValue<string>().Should().Contain("create_knowledge");
    }

    [Fact]
    public async Task Stateless2026_SkillsListAndRead_WriteZeroSessions()
    {
        using var http = _host.CreateMcpClient();
        var writesBefore = _host.SessionStore.Writes;

        using var list = await http.SendAsync(Post2026("skills/list"));
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var listJson = await ReadMessageAsync(list);
        listJson!["result"]!["ttlMs"]!.GetValue<long>().Should().Be(McpProtocolSetup.DefaultToolsListTtlMs);
        listJson["result"]!["cacheScope"]!.GetValue<string>().Should().Be("private");

        const string resourceUri = "skill://knowz-vault-research/references/tool-selection.md";
        using var read = await http.SendAsync(Post2026("resources/read", new JsonObject
        {
            ["uri"] = resourceUri,
        }, name: resourceUri));
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadMessageAsync(read))!["result"]!["contents"]![0]!["text"]!.GetValue<string>()
            .Should().Contain("get_vault_map");

        _host.SessionStore.Writes.Should().Be(writesBefore, "2026-07-28 skills requests must remain stateless");
    }
}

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
