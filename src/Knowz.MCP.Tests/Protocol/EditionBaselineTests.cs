using Xunit;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace Knowz.MCP.Tests.Protocol;

public sealed class EditionBaselineTests
{
    // Sorted complete tools/list payload captured before the edition split.
    [Fact]
    public async Task ListContract()
    {
        await using var host = new SelfHostedMcpProtocolTestHost();
        using var client = host.CreateMcpClient();
        using var result = await client.SendAsync(McpProtocolTestHost.Post2026("tools/list"));
        result.EnsureSuccessStatusCode();
        var list = (await McpProtocolTestHost.ReadMessageAsync(result))!["result"]!["tools"]!.AsArray();
        var tools = list.OrderBy(t => t!["name"]!.GetValue<string>(), StringComparer.Ordinal);
        var json = string.Join("\n", tools.Select(t => t!.ToJsonString()));
        Assert.Equal("3BE7D0FFE8DB9A571CB76116A1696766B127EA8FBF6E1CCEB19E3C1F4041F18B",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
    }
}
