using FluentAssertions;
using Knowz.MCP.Config;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Knowz.MCP.Tests.Protocol;

public class McpProtocolSetupTests
{
    private static IConfiguration Config(string? ttl) => new ConfigurationBuilder()
        .AddInMemoryCollection(ttl is null ? [] : [new KeyValuePair<string, string?>("MCP:ToolsListCacheTtlSeconds", ttl)])
        .Build();

    [Theory]
    [InlineData(null, McpProtocolSetup.DefaultToolsListTtlMs)]
    [InlineData("", McpProtocolSetup.DefaultToolsListTtlMs)]
    [InlineData("5m", McpProtocolSetup.DefaultToolsListTtlMs)]        // malformed: default, never a startup crash
    [InlineData("0", 0L)]                                            // disables client caching
    [InlineData("60", 60_000L)]
    [InlineData("-5", 0L)]
    [InlineData("99999999999999999", McpProtocolSetup.MaxToolsListTtlMs)] // no overflow to a negative value
    public void ResolveToolsListTtl_IsLenientAndClamped(string? configured, long expectedMs)
    {
        McpProtocolSetup.ResolveToolsListTtl(Config(configured)).TotalMilliseconds.Should().Be(expectedMs);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("2025-11-25", false)]
    [InlineData("2026-07-28", true)]
    [InlineData(" 2026-07-28 ", true)]
    [InlineData("2027-01-01", true)]
    public void IsStatelessProtocolVersion_GatesOn20260728(string? version, bool expected)
    {
        McpProtocolSetup.IsStatelessProtocolVersion(version).Should().Be(expected);
    }
}
