using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Knowz.MCP.Config;
using Knowz.MCP.Services;
using Knowz.MCP.Services.Proxy;
using Knowz.MCP.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Xunit;

namespace Knowz.MCP.Tests.Config;

/// <summary>
/// MCP_SelfHostedToolContract VERIFY-T1, T2, T4, T5, T6, T13, T14.
///
/// The self-hosted edition ships the SAME binary as hosted MCP (api.knowz.io); only
/// MCP:BackendMode differs. These tests pin both halves of that switch: the SH surface is
/// filtered and SH-true, and the proxy surface is byte-unchanged.
/// </summary>
public class SelfHostedToolVisibilityTests
{
    /// <summary>Every [McpServerTool(Name = ...)] declared on KnowzProxyTools.</summary>
    private static IReadOnlyList<string> DeclaredToolNames() =>
        typeof(KnowzProxyTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a is not null)
            .Select(a => a!.Name!)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

    private static McpServerOptions BuildOptions(string? backendMode)
    {
        var values = new Dictionary<string, string?>();
        if (backendMode is not null)
            values["MCP:BackendMode"] = backendMode;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddMcpServer().WithTools<KnowzProxyTools>();

        // Mirrors Program.cs exactly — the filter is registered through the same extension.
        services.AddSelfHostedToolVisibility(configuration);

        return services.BuildServiceProvider().GetRequiredService<IOptions<McpServerOptions>>().Value;
    }

    private static IReadOnlyList<string> AdvertisedNames(McpServerOptions options) =>
        options.ToolCollection!.Select(t => t.ProtocolTool.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();

    // ---- VERIFY-T1 -------------------------------------------------------

    [Theory]
    [InlineData("create_knowledge", "selfhosted")]
    [InlineData("update_knowledge", "selfhosted")]
    [InlineData("create_knowledge", "proxy")]
    [InlineData("update_knowledge", "proxy")]
    public void KnowledgeTools_AdvertiseEnrichmentCapabilityForSelectedBackend(string toolName, string backendMode)
    {
        var options = BuildOptions(backendMode);
        options.ToolCollection!.TryGetPrimitive(toolName, out var tool).Should().BeTrue();
        var parameter = tool!.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("enrichment");
        parameter.GetProperty("default").GetBoolean().Should().BeTrue();
        if (backendMode == "selfhosted")
        {
            tool.ProtocolTool.Description.Should().Contain("enrichment=false").And.Contain("unavailable");
            parameter.GetProperty("description").GetString().Should().Contain("rejected");
        }
        else
        {
            tool.ProtocolTool.Description.Should().Contain("enrichment=false").And.Contain("search");
            parameter.GetProperty("description").GetString().Should().Contain("indexing");
        }
    }

    [Fact]
    public void SelfHostedMode_AdvertisesDeclaredMinusHiddenTools()
    {
        var advertised = AdvertisedNames(BuildOptions("selfhosted"));

        advertised.Should().HaveCount(
            DeclaredToolNames().Count - SelfHostedToolVisibility.HiddenTools.Count,
            "the advertised count is derived from the hidden set, never hard-coded");
        advertised.Should().NotIntersectWith(SelfHostedToolVisibility.HiddenTools);
    }

    [Fact]
    public void SelfHostedMode_HidesEveryNameInTheFrozenHiddenSet()
    {
        var advertised = AdvertisedNames(BuildOptions("selfhosted"));

        foreach (var hidden in SelfHostedToolVisibility.HiddenTools)
            advertised.Should().NotContain(hidden);
    }

    [Theory]
    [InlineData("get_agent")]
    [InlineData("list_agents")]
    [InlineData("send_agent_message")]
    [InlineData("wake_agent")]
    public void HostedAgentWorkspaceToolsAreHiddenOnlyOnPublicSelfHosted(string toolName)
    {
        AdvertisedNames(BuildOptions("selfhosted")).Should().NotContain(toolName);
        AdvertisedNames(BuildOptions("proxy")).Should().Contain(toolName);
    }

    // ---- MCP_ConsolidationTools VERIFY-MC9 (R9) -------------------------
    // Consolidation is a platform feature: the proxy declares the three tools (hosted MCP
    // advertises them), and the public self-hosted edition hides them.

    [Theory]
    [InlineData("preview_consolidation")]
    [InlineData("consolidate_knowledge_items")]
    [InlineData("get_consolidation_status")]
    public void ConsolidationTools_AreHiddenOnSelfHosted_AndAdvertisedByTheProxy(string toolName)
    {
        DeclaredToolNames().Should().Contain(toolName);
        SelfHostedToolVisibility.HiddenTools.Should().Contain(toolName);
        AdvertisedNames(BuildOptions("selfhosted")).Should().NotContain(toolName);
        AdvertisedNames(BuildOptions("proxy")).Should().Contain(toolName);
    }

    [Theory]
    [InlineData("preview_consolidation", "knowledgeIds,strategy,targetVaultId,title")]
    [InlineData("consolidate_knowledge_items", "knowledgeIds,targetVaultId,strategy,title,userGuidance,idempotencyKey")]
    [InlineData("get_consolidation_status", "consolidationId")]
    public void ConsolidationTools_SchemaMirrorsTheHostedArguments_WithNoRevokeSourceShares(
        string toolName, string expectedProperties)
    {
        BuildOptions("proxy").ToolCollection!.TryGetPrimitive(toolName, out var tool).Should().BeTrue();

        var properties = tool!.ProtocolTool.InputSchema.GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).ToList();

        properties.Should().BeEquivalentTo(expectedProperties.Split(','));
        properties.Should().NotContain("revokeSourceShares", "MCP deliberately does not expose share revocation (R5)");
    }

    [Fact]
    public async Task PreviewConsolidation_ForwardsNameAndArgumentsUnchanged()
    {
        var backend = new RecordingToolBackend();
        var ids = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };
        var vaultId = Guid.NewGuid().ToString();

        await NewProxyTools(backend).PreviewConsolidation(
            knowledgeIds: ids, strategy: "StructuredMerge", targetVaultId: vaultId, title: "Merged");

        backend.LastToolName.Should().Be("preview_consolidation");
        backend.LastArguments.Keys.Should().BeEquivalentTo("knowledgeIds", "strategy", "targetVaultId", "title");
        backend.LastArguments["knowledgeIds"].Should().BeSameAs(ids);
        backend.LastArguments["strategy"].Should().Be("StructuredMerge");
        backend.LastArguments["targetVaultId"].Should().Be(vaultId);
        backend.LastArguments["title"].Should().Be("Merged");
    }

    [Fact]
    public async Task PreviewConsolidation_OmitsAbsentOptionalArguments_AndDoesNotValidate()
    {
        var backend = new RecordingToolBackend();
        var oneId = new[] { "not-a-guid" };

        // The hosted tool owns validation (2..25 GUIDs); the proxy forwards as-is.
        await NewProxyTools(backend).PreviewConsolidation(knowledgeIds: oneId);

        backend.LastToolName.Should().Be("preview_consolidation");
        backend.LastArguments.Keys.Should().BeEquivalentTo("knowledgeIds");
        backend.LastArguments["knowledgeIds"].Should().BeSameAs(oneId);
    }

    [Fact]
    public async Task ConsolidateKnowledgeItems_ForwardsNameAndArgumentsUnchanged()
    {
        var backend = new RecordingToolBackend();
        var ids = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };
        var vaultId = Guid.NewGuid().ToString();

        await NewProxyTools(backend).ConsolidateKnowledgeItems(
            knowledgeIds: ids,
            targetVaultId: vaultId,
            strategy: "AiSynthesized",
            title: "Merged",
            userGuidance: "Keep the newest figures",
            idempotencyKey: "client:retry-1");

        backend.LastToolName.Should().Be("consolidate_knowledge_items");
        backend.LastArguments.Keys.Should().BeEquivalentTo(
            "knowledgeIds", "targetVaultId", "strategy", "title", "userGuidance", "idempotencyKey");
        backend.LastArguments["knowledgeIds"].Should().BeSameAs(ids);
        backend.LastArguments["targetVaultId"].Should().Be(vaultId);
        backend.LastArguments["strategy"].Should().Be("AiSynthesized");
        backend.LastArguments["title"].Should().Be("Merged");
        backend.LastArguments["userGuidance"].Should().Be("Keep the newest figures");
        backend.LastArguments["idempotencyKey"].Should().Be("client:retry-1");
    }

    [Fact]
    public async Task ConsolidateKnowledgeItems_MissingTargetVault_IsForwardedForTheHostedToolToReject()
    {
        var backend = new RecordingToolBackend();
        var ids = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };

        await NewProxyTools(backend).ConsolidateKnowledgeItems(knowledgeIds: ids);

        backend.LastToolName.Should().Be("consolidate_knowledge_items");
        backend.LastArguments.Keys.Should().BeEquivalentTo("knowledgeIds");
    }

    [Fact]
    public async Task GetConsolidationStatus_ForwardsNameAndIdUnchanged()
    {
        var backend = new RecordingToolBackend();
        var consolidationId = Guid.NewGuid().ToString();

        await NewProxyTools(backend).GetConsolidationStatus(consolidationId: consolidationId);

        backend.LastToolName.Should().Be("get_consolidation_status");
        backend.LastArguments.Keys.Should().BeEquivalentTo("consolidationId");
        backend.LastArguments["consolidationId"].Should().Be(consolidationId);
    }

    private static KnowzProxyTools NewProxyTools(IToolBackend backend) =>
        new(backend,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            NullLogger<KnowzProxyTools>.Instance);

    private sealed class RecordingToolBackend : IToolBackend
    {
        public string? LastToolName { get; private set; }
        public Dictionary<string, object> LastArguments { get; private set; } = new();

        public Task<string> ExecuteToolAsync(
            string toolName,
            Dictionary<string, object> arguments,
            CancellationToken cancellationToken = default)
        {
            LastToolName = toolName;
            LastArguments = new Dictionary<string, object>(arguments);
            return Task.FromResult("{}");
        }
    }

    // ---- VERIFY-T2 (api.knowz.io regression guard, R5) --------------------

    [Theory]
    [InlineData("proxy")]
    [InlineData(null)]
    [InlineData("Proxy")]
    public void ProxyMode_AdvertisesEveryDeclaredTool(string? backendMode)
    {
        var advertised = AdvertisedNames(BuildOptions(backendMode));

        advertised.Should().BeEquivalentTo(DeclaredToolNames());
        foreach (var hidden in SelfHostedToolVisibility.HiddenTools)
            advertised.Should().Contain(hidden, "proxy mode must be byte-unchanged");
    }

    // ---- VERIFY-T4 -------------------------------------------------------

    [Fact]
    public void SelfHostedMode_AmendKnowledgeDescription_DoesNotLie()
    {
        var options = BuildOptions("selfhosted");
        options.ToolCollection!.TryGetPrimitive("amend_knowledge", out var tool).Should().BeTrue();

        var description = tool!.ProtocolTool.Description!;
        description.Should().NotContainEquivalentOf("DEPRECATED");
        description.Should().NotContainEquivalentOf("queued");
        description.Should().NotContain("amend_knowledge_async");
        description.Should().NotContain("get_amend_request_status");
        description.Should().ContainEquivalentOf("synchronous");
    }

    [Fact]
    public void ProxyMode_AmendKnowledgeDescription_KeepsOriginalWording()
    {
        var options = BuildOptions("proxy");
        options.ToolCollection!.TryGetPrimitive("amend_knowledge", out var tool).Should().BeTrue();

        tool!.ProtocolTool.Description.Should().Contain("DEPRECATED");
        tool.ProtocolTool.Description.Should().Contain("amend_knowledge_async");
    }

    [Theory]
    [InlineData("ask_question")]
    [InlineData("list_vaults")]
    public void SelfHostedMode_DropsSharedVaultProse(string toolName)
    {
        var options = BuildOptions("selfhosted");
        options.ToolCollection!.TryGetPrimitive(toolName, out var tool).Should().BeTrue();

        tool!.ProtocolTool.Description.Should().NotContainEquivalentOf("shared vault");

        var schema = tool.ProtocolTool.InputSchema.GetRawText();
        schema.Should().NotContainEquivalentOf("shared vault",
            "cross-tenant vault sharing does not exist in this edition");
    }

    [Fact]
    public void ProxyMode_KeepsSharedVaultProse()
    {
        var options = BuildOptions("proxy");
        options.ToolCollection!.TryGetPrimitive("list_vaults", out var tool).Should().BeTrue();

        tool!.ProtocolTool.InputSchema.GetRawText().Should().ContainEquivalentOf("shared");
    }

    [Fact]
    public void SelfHostedMode_UploadFileDescriptionParameter_SaysItHasNoEffect()
    {
        // The SH attach route binds AttachFileRequest(Guid FileRecordId) only, so upload_file's
        // `description` is inert here. It stays in the schema; the promise is what changes.
        var selfHosted = BuildOptions("selfhosted");
        selfHosted.ToolCollection!.TryGetPrimitive("upload_file", out var shTool).Should().BeTrue();

        using var shSchema = JsonDocument.Parse(shTool!.ProtocolTool.InputSchema.GetRawText());
        var shDescription = shSchema.RootElement
            .GetProperty("properties").GetProperty("description").GetProperty("description").GetString();
        shDescription.Should().Be(
            SelfHostedToolVisibility.SelfHostedParameterDescriptions["upload_file"]["description"]);

        var proxy = BuildOptions("proxy");
        proxy.ToolCollection!.TryGetPrimitive("upload_file", out var proxyTool).Should().BeTrue();
        using var proxySchema = JsonDocument.Parse(proxyTool!.ProtocolTool.InputSchema.GetRawText());
        proxySchema.RootElement.GetProperty("properties").GetProperty("description")
            .GetProperty("description").GetString().Should().NotBe(shDescription);
    }

    [Fact]
    public void SelfHostedMode_LeavesLoadBearingParameterProseAlone()
    {
        // create_vault's `description` IS forwarded to the SH API — the overlay must be tool-scoped.
        var options = BuildOptions("selfhosted");
        options.ToolCollection!.TryGetPrimitive("create_vault", out var tool).Should().BeTrue();

        using var schema = JsonDocument.Parse(tool!.ProtocolTool.InputSchema.GetRawText());
        schema.RootElement.GetProperty("properties").GetProperty("description")
            .GetProperty("description").GetString()
            .Should().NotContain("has no effect");
    }

    // ---- VERIFY-T5 (discriminates R9's two mechanisms) --------------------

    [Fact]
    public void SelfHostedMode_DescriptionOverlay_IsStableAcrossRepeatedReads()
    {
        var options = BuildOptions("selfhosted");
        options.ToolCollection!.TryGetPrimitive("amend_knowledge", out var tool).Should().BeTrue();

        var first = tool!.ProtocolTool.Description;
        var second = tool.ProtocolTool.Description;

        first.Should().Be(SelfHostedToolVisibility.SelfHostedDescriptions["amend_knowledge"]);
        second.Should().Be(first, "the overlay must survive a second read of ProtocolTool");
    }

    // ---- VERIFY-T6 -------------------------------------------------------

    [Theory]
    [InlineData("selfhosted", "ask_question")]
    [InlineData("selfhosted", "list_vaults")]
    [InlineData("proxy", "ask_question")]
    [InlineData("proxy", "list_vaults")]
    public void IncludeSharedVaults_StaysInTheSchema_InBothModes(string mode, string toolName)
    {
        var options = BuildOptions(mode);
        options.ToolCollection!.TryGetPrimitive(toolName, out var tool).Should().BeTrue();

        using var document = JsonDocument.Parse(tool!.ProtocolTool.InputSchema.GetRawText());
        document.RootElement.TryGetProperty("properties", out var properties).Should().BeTrue();
        properties.TryGetProperty("includeSharedVaults", out _)
            .Should().BeTrue("removing the parameter would change the hosted schema (R5/R8)");
    }

    [Fact]
    public void SelfHostedOverlay_DoesNotLeakIntoASubsequentProxyContainer()
    {
        // The SH overlay mutates tool instances. If the SDK handed out shared instances, filtering
        // one container would silently rewrite api.knowz.io's surface in the next one.
        _ = BuildOptions("selfhosted");

        var proxy = BuildOptions("proxy");

        AdvertisedNames(proxy).Should().BeEquivalentTo(DeclaredToolNames());
        proxy.ToolCollection!.TryGetPrimitive("amend_knowledge", out var tool).Should().BeTrue();
        tool!.ProtocolTool.Description.Should().Contain("DEPRECATED");
        tool.ProtocolTool.InputSchema.GetRawText().Should().NotContain("no cross-tenant vault sharing");
    }

    // ---- VERIFY-T13 (coverage guard, R13) --------------------------------

    [Fact]
    public void EveryDeclaredTool_IsInExactlyOneOf_Mappings_SpecialCases_Hidden()
    {
        var problems = SelfHostedToolVisibility.ClassifyCoverage(DeclaredToolNames());

        problems.Should().BeEmpty(
            "a tool in zero sets 404s or returns 'Unknown tool'; a tool in two sets has ambiguous dispatch");
    }

    [Fact]
    public void CoverageGuard_Fails_WhenAToolIsInNoSet()
    {
        var withProbe = DeclaredToolNames().Append("__probe__").ToList();

        var problems = SelfHostedToolVisibility.ClassifyCoverage(withProbe);

        problems.Should().ContainSingle().Which.Should().Contain("__probe__");
    }

    [Fact]
    public void CoverageGuard_Fails_WhenAToolIsInTwoSets()
    {
        // "upload_file" is a special case; pretending it is also hidden must be rejected.
        var problems = SelfHostedToolVisibility.ClassifyCoverage(
            DeclaredToolNames(),
            extraHidden: new[] { "upload_file" });

        problems.Should().ContainSingle().Which.Should().Contain("upload_file");
    }

    // ---- VERIFY-T14 (route manifest, R14) --------------------------------

    [Fact]
    public void EveryAdvertisedTool_CallsARouteTheSelfHostedApiActuallyExposes()
    {
        var missing = SelfHostedRouteManifest.MissingRoutes(SelfHostedRouteManifest.Routes);

        missing.Should().BeEmpty();
    }

    [Fact]
    public void RouteManifestGuard_Fails_WhenAnEntryIsPerturbed()
    {
        var perturbed = SelfHostedRouteManifest.Routes
            .Select(r => r == "/api/v1/knowledge" ? "/api/v2/knowledge" : r)
            .ToArray();

        var missing = SelfHostedRouteManifest.MissingRoutes(perturbed);

        missing.Should().NotBeEmpty("a renamed SH route must fail loudly, not 404 in a customer's agent");
    }

    [Fact]
    public void RouteManifest_CoversTheSpecialCaseUploadAndAttachHops()
    {
        SelfHostedRouteManifest.Routes.Should().Contain("/api/v1/files/upload");
        SelfHostedToolBackend.SelfHostedRouteTemplates["upload_file"]
            .Should().Contain("/api/v1/files/upload");
    }
}
