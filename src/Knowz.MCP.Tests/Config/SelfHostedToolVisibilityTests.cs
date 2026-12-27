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
/// The standalone build must be complete without the private declarations.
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

    [Fact]
    public void PublicRegistrationIsCompleteAndContainsNoPrivateAdapter()
    {
        var declared = DeclaredToolNames();
        Assert.Empty(SelfHostedToolVisibility.ClassifyCoverage(declared));
        Assert.Equal(declared, AdvertisedNames(BuildOptions("selfhosted")));
        Assert.Empty(declared.Intersect(SelfHostedToolVisibility.HiddenTools));
        var assembly = typeof(KnowzProxyTools).Assembly;
        Assert.Null(assembly.GetType("Knowz.MCP.Services.Proxy.ProxyToolBackend"));
        Assert.DoesNotContain(assembly.GetManifestResourceNames(),
            resource => resource.Contains("/hosted/") || resource.Contains("ToolText/"));
    }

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
