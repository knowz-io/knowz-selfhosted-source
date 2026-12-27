using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace Knowz.MCP.Config;

/// <summary>
/// The one source of MCP tool text: <c>ToolText/mcp-tool-text.json</c>, embedded in this assembly.
///
/// A tool named in the file's <c>knowz-mcp</c> section takes its description and its parameter text from
/// the file and carries no <c>[Description]</c> attribute; every other tool keeps its attributes and can
/// move in later by adding an entry. The file holds named variants of the text (the text served until
/// 2026-12-24 as <c>long</c>, a shorter one as <c>short</c>); <c>MCP:ToolTextVariant</c> chooses one and
/// the file's <c>defaultVariant</c> is served otherwise. The local MCP server of the CLI reads its own
/// section of the same file.
///
/// Text only: a variant cannot add, remove or retype a parameter. Applied once at startup to the SDK's
/// tool collection, in every backend mode, before the self-hosted filter (which hides the code graph
/// tools). Nothing here is per request, so every copy of the server answers the same.
/// </summary>
public static class McpToolText
{
    public const string ResourceName = "Knowz.MCP.ToolText/mcp-tool-text.json";
    public const string ServerKey = "knowz-mcp";

    /// <summary>Configuration key (environment: <c>MCP__ToolTextVariant</c>) that names the variant to serve.</summary>
    public const string VariantConfigurationKey = "MCP:ToolTextVariant";

    public sealed record ToolText(string Description, IReadOnlyDictionary<string, string> Parameters);

    public sealed record Variant(string Name, IReadOnlyDictionary<string, ToolText> Tools);

    public sealed record Source(
        string DefaultVariant,
        IReadOnlyDictionary<string, Variant> Variants,
        IReadOnlyDictionary<string, string> Help);

    private static readonly Lazy<Source> Loaded = new(Read, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The <c>knowz-mcp</c> section of the source file.</summary>
    public static Source Load() => Loaded.Value;

    /// <summary>The named variant, or the default one for no name and for a name the file does not hold.</summary>
    public static Variant ResolveVariant(string? requested)
    {
        var source = Load();
        return !string.IsNullOrWhiteSpace(requested) && source.Variants.TryGetValue(requested.Trim(), out var variant)
            ? variant
            : source.Variants[source.DefaultVariant];
    }

    /// <summary>The on-demand reference of a tool (<c>graph_query op=help</c>), or null when it has none.</summary>
    public static string? Help(string toolName) =>
        Load().Help.TryGetValue(toolName, out var text) ? text : null;

    /// <summary>
    /// Registers the text of the configured variant. Call after <c>AddMcpServer(...).WithTools&lt;T&gt;()</c>,
    /// so the SDK has populated <c>ToolCollection</c>, and before <c>AddSelfHostedToolVisibility</c>.
    /// </summary>
    public static IServiceCollection AddMcpToolText(this IServiceCollection services, IConfiguration configuration)
    {
        var variant = ResolveVariant(configuration[VariantConfigurationKey]);
        services.Configure<McpServerOptions>(options => Apply(options, variant));
        return services;
    }

    /// <summary>Writes a variant's text onto the advertised tools in place. Idempotent.</summary>
    public static void Apply(McpServerOptions options, Variant variant)
    {
        var tools = options.ToolCollection;
        if (tools is null)
            return;

        foreach (var (name, text) in variant.Tools)
        {
            if (!tools.TryGetPrimitive(name, out var tool) || tool is null)
                continue;

            tool.ProtocolTool.Description = text.Description;
            tool.ProtocolTool.InputSchema = WithParameterText(tool.ProtocolTool.InputSchema, text.Parameters);
        }
    }

    /// <summary>
    /// The schema with exactly the given parameter text: a described parameter gets its text as the first
    /// member (where the SDK puts an attribute's text), any other parameter gets none. Parameters are
    /// neither added nor removed.
    /// </summary>
    private static JsonElement WithParameterText(JsonElement schema, IReadOnlyDictionary<string, string> text)
    {
        if (schema.ValueKind != JsonValueKind.Object || JsonNode.Parse(schema.GetRawText()) is not JsonObject root)
            return schema;
        if (root["properties"] is not JsonObject properties)
            return schema;

        foreach (var name in properties.Select(p => p.Key).ToList())
        {
            if (properties[name] is not JsonObject property)
                continue;

            var rewritten = new JsonObject();
            if (text.TryGetValue(name, out var prose))
                rewritten["description"] = prose;
            foreach (var (key, value) in property.ToList())
            {
                if (key == "description")
                    continue;
                property.Remove(key);
                rewritten[key] = value;
            }

            properties[name] = rewritten;
        }

        using var document = JsonDocument.Parse(root.ToJsonString());
        return document.RootElement.Clone();
    }

    private static Source Read()
    {
        using var stream = typeof(McpToolText).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing from Knowz.MCP.");
        using var document = JsonDocument.Parse(stream);
        var section = document.RootElement.GetProperty("servers").GetProperty(ServerKey);

        var variants = new Dictionary<string, Variant>(StringComparer.Ordinal);
        foreach (var variant in section.GetProperty("variants").EnumerateObject())
        {
            var tools = new Dictionary<string, ToolText>(StringComparer.Ordinal);
            foreach (var tool in variant.Value.GetProperty("tools").EnumerateObject())
            {
                var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
                if (tool.Value.TryGetProperty("parameters", out var written))
                    foreach (var parameter in written.EnumerateObject())
                        parameters[parameter.Name] = parameter.Value.GetString() ?? string.Empty;
                tools[tool.Name] = new ToolText(tool.Value.GetProperty("description").GetString() ?? string.Empty, parameters);
            }

            variants[variant.Name] = new Variant(variant.Name, tools);
        }

        var defaultVariant = section.GetProperty("defaultVariant").GetString() ?? string.Empty;
        if (!variants.ContainsKey(defaultVariant))
            throw new InvalidOperationException($"{ResourceName}: servers.{ServerKey}.defaultVariant names no variant.");

        var help = new Dictionary<string, string>(StringComparer.Ordinal);
        if (section.TryGetProperty("help", out var helpSection))
            foreach (var entry in helpSection.EnumerateObject())
                help[entry.Name] = entry.Value.GetString() ?? string.Empty;

        return new Source(defaultVariant, variants, help);
    }
}
