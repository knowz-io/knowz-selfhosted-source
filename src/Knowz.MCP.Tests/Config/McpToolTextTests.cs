using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Knowz.MCP.Config;
using Knowz.MCP.Tests.Protocol;
using Knowz.MCP.Tools;
using Microsoft.AspNetCore.Hosting;
using ModelContextProtocol.Server;
using Xunit;

namespace Knowz.MCP.Tests.Config;

/// <summary>
/// The one source of MCP tool text is ToolText/mcp-tool-text.json, embedded in Knowz.MCP.dll. These
/// tests read that file and compare it with what the real server answers to <c>tools/list</c>, so a
/// description that differs from the source fails here whatever the reason. The local MCP server of
/// the CLI is held to the same file by cli/packages/cli/src/lib/mcp-tool-text.test.ts.
/// </summary>
public sealed class McpToolTextTests
{
    private static readonly string[] CodeGraphTools = ["graph_query", "git_code_graph_scope", "git_hub_summaries"];

    /// <summary>The real Program, in proxy mode, told which variant of the tool text to serve.</summary>
    private sealed class VariantHost(string? variant) : McpProtocolTestHost
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            if (variant is not null) builder.UseSetting(McpToolText.VariantConfigurationKey, variant);
        }
    }

    private static JsonObject SourceFile()
    {
        using var stream = typeof(McpToolText).Assembly.GetManifestResourceStream(McpToolText.ResourceName);
        stream.Should().NotBeNull("the source file is embedded in Knowz.MCP.dll");
        return JsonNode.Parse(stream!)!.AsObject();
    }

    private static JsonObject HostedSection() => SourceFile()["servers"]!["knowz-mcp"]!.AsObject();

    private static async Task<Dictionary<string, JsonObject>> ServedToolsAsync(string? variant)
    {
        await using var host = new VariantHost(variant);
        using var client = host.CreateMcpClient();
        using var response = await client.SendAsync(McpProtocolTestHost.Post2026("tools/list"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var message = await McpProtocolTestHost.ReadMessageAsync(response);
        return message!["result"]!["tools"]!.AsArray().ToDictionary(t => t!["name"]!.GetValue<string>(), t => t!.AsObject());
    }

    private static Dictionary<string, string> ServedParameterText(JsonObject tool) =>
        tool["inputSchema"]!["properties"]!.AsObject()
            .Where(p => p.Value?["description"] is not null)
            .ToDictionary(p => p.Key, p => p.Value!["description"]!.GetValue<string>());

    public static IEnumerable<object[]> Variants() =>
        HostedSection()["variants"]!.AsObject().Select(v => new object[] { v.Key });

    [Fact]
    public void Source_HoldsALongAndAShortVariant_ForEveryCodeGraphTool()
    {
        var section = HostedSection();
        var variants = section["variants"]!.AsObject();
        variants.Select(v => v.Key).Should().Contain(["long", "short"]);
        variants.ContainsKey(section["defaultVariant"]!.GetValue<string>()).Should().BeTrue();
        foreach (var (name, variant) in variants)
            variant!["tools"]!.AsObject().Select(t => t.Key).Should().BeEquivalentTo(CodeGraphTools, $"variant {name} describes the code graph tools");
        McpToolText.Load().DefaultVariant.Should().Be(section["defaultVariant"]!.GetValue<string>());
        McpToolText.Load().Variants.Keys.Should().BeEquivalentTo(variants.Select(v => v.Key));
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task EachVariant_IsServedExactlyAsWritten(string variant)
    {
        var written = HostedSection()["variants"]![variant]!["tools"]!.AsObject();
        var served = await ServedToolsAsync(variant);

        foreach (var (name, text) in written)
        {
            served.Should().ContainKey(name);
            var tool = served[name];
            tool["description"]!.GetValue<string>().Should().Be(text!["description"]!.GetValue<string>(), $"{variant}/{name}");

            // Parameter text is exactly the source's: a parameter the variant does not describe has none.
            var expected = (text["parameters"]?.AsObject() ?? new JsonObject())
                .ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
            ServedParameterText(tool).Should().Equal(expected, $"{variant}/{name}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-such-variant")]
    public async Task NoSetting_OrAnUnknownOne_ServesTheDefaultVariant(string? setting)
    {
        var byDefault = HostedSection()["defaultVariant"]!.GetValue<string>();
        var expected = await ServedToolsAsync(byDefault);
        var served = await ServedToolsAsync(setting);
        foreach (var name in CodeGraphTools)
            served[name].ToJsonString().Should().Be(expected[name].ToJsonString());
        McpToolText.ResolveVariant(setting).Name.Should().Be(byDefault);
    }

    [Fact]
    public async Task Variants_ChangeTextOnly_NeverANameAParameterOrAType()
    {
        static string Shape(JsonObject tool)
        {
            var copy = tool.DeepClone().AsObject();
            copy.Remove("description");
            foreach (var property in copy["inputSchema"]!["properties"]!.AsObject()) property.Value!.AsObject().Remove("description");
            return copy.ToJsonString();
        }

        var longTools = await ServedToolsAsync("long");
        var shortTools = await ServedToolsAsync("short");
        shortTools.Keys.Should().BeEquivalentTo(longTools.Keys);
        foreach (var (name, tool) in longTools) Shape(shortTools[name]).Should().Be(Shape(tool), name);
    }

    [Fact]
    public void ToolsInTheSource_CarryNoTextOfTheirOwn_AndTheSourceNamesOnlyRealParameters()
    {
        var methods = typeof(KnowzProxyTools).GetMethods()
            .Select(m => (Method: m, Tool: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(m => m.Tool is not null)
            .ToDictionary(m => m.Tool!.Name!, m => m.Method);

        foreach (var (variant, body) in HostedSection()["variants"]!.AsObject())
        {
            foreach (var (name, text) in body!["tools"]!.AsObject())
            {
                methods.Should().ContainKey(name, $"{variant} names a tool the server has");
                var method = methods[name];
                method.GetCustomAttribute<DescriptionAttribute>().Should().BeNull($"{name} takes its description from the source file only");
                var parameters = method.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)).ToList();
                parameters.Should().OnlyContain(p => p.GetCustomAttribute<DescriptionAttribute>() == null, $"{name} takes its parameter text from the source file only");
                foreach (var parameter in text!["parameters"]?.AsObject() ?? new JsonObject())
                    parameters.Select(p => p.Name).Should().Contain(parameter.Key, $"{variant}/{name}");
            }
        }
    }

    [Fact]
    public async Task ToolsOutsideTheSource_KeepTheTextInTheirAttributes()
    {
        var served = await ServedToolsAsync("short");
        var outside = typeof(KnowzProxyTools).GetMethods()
            .Select(m => (Tool: m.GetCustomAttribute<McpServerToolAttribute>(), Text: m.GetCustomAttribute<DescriptionAttribute>()))
            .Where(m => m.Tool is not null && !CodeGraphTools.Contains(m.Tool.Name))
            .ToList();
        outside.Should().NotBeEmpty();
        foreach (var (tool, text) in outside)
            served[tool!.Name!]["description"]!.GetValue<string>().Should().Be(text!.Description, tool.Name);
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task EveryVariant_KeepsTheLinesThatStopAMisreading(string variant)
    {
        var graph = (await ServedToolsAsync(variant))["graph_query"];
        var description = graph["description"]!.GetValue<string>();
        description.Should().Contain("never file content");
        description.Should().Contain("completeness proof");
        description.Should().Contain("evidence tier");
        // A call site that only names a symbol is not a resolved caller, and the text says so.
        ServedParameterText(graph)["confidence"].Should().MatchRegex("unresolved \\((also|adds) call sites that only name the symbol\\)");
        ServedParameterText(graph)["confidence"].Should().Contain("verified, proven, inferred (default), candidate or unresolved");
    }

    [Fact]
    public async Task ShortVariant_IsSmaller_AndSendsTheReaderToHelpForWhatItLeavesOut()
    {
        var longTools = await ServedToolsAsync("long");
        var shortTools = await ServedToolsAsync("short");
        foreach (var name in CodeGraphTools)
            shortTools[name].ToJsonString().Length.Should().BeLessThan(longTools[name].ToJsonString().Length, name);
        // At least a fifth smaller; what is left is the parameter list itself, which is not text.
        shortTools["graph_query"].ToJsonString().Length.Should().BeLessThan(longTools["graph_query"].ToJsonString().Length * 4 / 5);

        var description = shortTools["graph_query"]["description"]!.GetValue<string>();
        foreach (var operation in new[] { "op=explore", "op=impact", "op=health", "op=help" }) description.Should().Contain(operation);
    }

    [Fact]
    public async Task GraphQueryHelp_IsInTheSource_NamesEveryOperationAndParameter_AndIsAnsweredWithoutTheBackend()
    {
        var help = HostedSection()["help"]!["graph_query"]!.GetValue<string>();
        McpToolText.Help("graph_query").Should().Be(help);
        McpToolText.Help("search_knowledge").Should().BeNull();

        await using var host = new VariantHost("short");
        using var client = host.CreateMcpClient();
        using var list = await client.SendAsync(McpProtocolTestHost.Post2026("tools/list"));
        var graph = (await McpProtocolTestHost.ReadMessageAsync(list))!["result"]!["tools"]!.AsArray()
            .Single(t => t!["name"]!.GetValue<string>() == "graph_query")!;
        var properties = graph["inputSchema"]!["properties"]!.AsObject();
        foreach (var operation in properties["op"]!["enum"]!.AsArray().Where(v => v is not null).Select(v => v!.GetValue<string>()))
            if (operation != "help") help.Should().Contain(operation);
        foreach (var parameter in properties.Select(p => p.Key).Where(p => p != "op"))
            help.Should().Contain(parameter, "the help text is where a parameter without schema text is explained");

        using var call = await client.SendAsync(McpProtocolTestHost.Post2026("tools/call", new JsonObject
        {
            ["name"] = "graph_query",
            ["arguments"] = new JsonObject { ["op"] = "help" },
        }, name: "graph_query"));
        call.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await McpProtocolTestHost.ReadMessageAsync(call))!["result"]!;
        result["isError"]?.GetValue<bool>().Should().NotBe(true);
        var payload = JsonDocument.Parse(result["content"]![0]!["text"]!.GetValue<string>()).RootElement;
        payload.GetProperty("op").GetString().Should().Be("help");
        payload.GetProperty("text").GetString().Should().Be(help);
        host.Backend.Calls.Should().BeEmpty("help is answered by the MCP server from the source file");
    }

    [Fact]
    public async Task SelfHostedMode_StillHidesTheCodeGraphTools()
    {
        await using var host = new SelfHostedMcpProtocolTestHost();
        using var client = host.CreateMcpClient();
        using var response = await client.SendAsync(McpProtocolTestHost.Post2026("tools/list"));
        var names = (await McpProtocolTestHost.ReadMessageAsync(response))!["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>()).ToList();
        names.Should().NotContain(CodeGraphTools);
        names.Should().Contain("search_knowledge");
    }
}
