using System.Reflection;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace Knowz.MCP.Config;

/// <summary>
/// Registers SEP-2640 Skills over MCP (<c>io.modelcontextprotocol/skills</c>, spec
/// <c>MCP_SkillsExtension</c>) from embedded playbooks compiled into <c>Knowz.MCP.dll</c>.
///
/// Hosted/proxy mode serves the canonical <c>knowz-vault-*</c> playbooks matching
/// <c>knowz-io/knowz-skills</c>; self-hosted mode serves edition-honest variants referencing only
/// tools visible under <see cref="SelfHostedToolVisibility"/>. Both editions share deterministic
/// ordinal ordering and 2026-07-28 private cache hints (<c>ttlMs</c> / <c>cacheScope: "private"</c>).
/// </summary>
public static class McpSkillsSetup
{
    private const string EmbeddedPrefix = "Knowz.MCP.Skills/";

    /// <summary>
    /// Registers Knowz's embedded SEP-2640 skill packages and 2026-07-28 listing/get policies
    /// on the MCP server builder.
    /// </summary>
    public static IMcpServerBuilder AddKnowzMcpSkills(
        this IMcpServerBuilder builder,
        IConfiguration configuration,
        TimeSpan listTtl)
    {
        var isSelfHosted = SelfHostedToolVisibility.IsSelfHosted(configuration);
        var packages = LoadSkillPackages(isSelfHosted);

        return builder
            .WithSkillPackages(packages)
            .WithSkills(options =>
            {
                options.ListSkillsFilters.Add(next => async (context, cancellationToken) =>
                    ApplySkillsListPolicy(
                        await next(context, cancellationToken),
                        context.JsonRpcRequest.Context?.ProtocolVersion,
                        listTtl));

                options.GetSkillFilters.Add(next => async (context, cancellationToken) =>
                    ApplyGetSkillPolicy(
                        await next(context, cancellationToken),
                        context.JsonRpcRequest.Context?.ProtocolVersion,
                        listTtl));
            });
    }

    /// <summary>
    /// Loads and validates all embedded skill packages for the active edition from this assembly.
    /// </summary>
    public static IReadOnlyList<McpServerSkillPackage> LoadSkillPackages(bool isSelfHosted)
    {
        var assembly = typeof(McpSkillsSetup).Assembly;
        var editionPrefix = $"{EmbeddedPrefix}{(isSelfHosted ? "selfhosted" : "hosted")}/";

        var filesBySkill = new SortedDictionary<string, List<McpServerSkillFile>>(StringComparer.Ordinal);

        foreach (var rawResourceName in assembly.GetManifestResourceNames())
        {
            var normalized = rawResourceName.Replace('\\', '/');
            if (!normalized.StartsWith(editionPrefix, StringComparison.Ordinal))
                continue;

            var remainder = normalized[editionPrefix.Length..];
            var slash = remainder.IndexOf('/');
            if (slash <= 0 || slash == remainder.Length - 1)
                continue;

            var skillId = remainder[..slash];
            var relativePath = remainder[(slash + 1)..];

            using var stream = assembly.GetManifestResourceStream(rawResourceName)
                ?? throw new InvalidOperationException($"Embedded MCP skill resource stream missing: {rawResourceName}");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();

            if (!filesBySkill.TryGetValue(skillId, out var list))
            {
                list = [];
                filesBySkill[skillId] = list;
            }

            list.Add(new McpServerSkillFile
            {
                Path = relativePath,
                Content = bytes,
                MimeType = ResolveMimeType(relativePath),
            });
        }

        if (filesBySkill.Count == 0)
        {
            throw new InvalidOperationException(
                $"No embedded MCP skills found under '{editionPrefix}' in assembly '{assembly.GetName().Name}'.");
        }

        var packages = new List<McpServerSkillPackage>(filesBySkill.Count);
        foreach (var (skillId, files) in filesBySkill)
        {
            files.Sort((left, right) =>
            {
                if (string.Equals(left.Path, SkillsProtocol.SkillFileName, StringComparison.Ordinal)) return -1;
                if (string.Equals(right.Path, SkillsProtocol.SkillFileName, StringComparison.Ordinal)) return 1;
                return StringComparer.Ordinal.Compare(left.Path, right.Path);
            });

            packages.Add(McpServerSkillPackage.Create(
                files,
                new McpServerSkillPackageCreateOptions
                {
                    Uri = $"skill://{skillId}/{SkillsProtocol.SkillFileName}",
                }));
        }

        return packages;
    }

    /// <summary>
    /// Deterministic ordinal ordering by skill URI for every revision, plus 2026-07-28 private
    /// cache hints (<c>ttlMs</c> / <c>cacheScope: "private"</c>). Handshake revisions omit cache fields.
    /// </summary>
    public static ListSkillsResult ApplySkillsListPolicy(ListSkillsResult result, string? protocolVersion, TimeSpan ttl)
    {
        if (result.Skills is { Count: > 1 } skills)
            result.Skills = skills.OrderBy(s => s.Uri, StringComparer.Ordinal).ToList();

        if (McpProtocolSetup.IsStatelessProtocolVersion(protocolVersion))
        {
            result.TimeToLive ??= ttl;
            result.CacheScope = CacheScope.Private;
        }
        else
        {
            result.TimeToLive = null;
            result.CacheScope = null;
        }

        return result;
    }

    /// <summary>
    /// Applies 2026-07-28 private cache hints to <c>skills/get</c> responses; handshake revisions omit them.
    /// </summary>
    public static GetSkillResult ApplyGetSkillPolicy(GetSkillResult result, string? protocolVersion, TimeSpan ttl)
    {
        if (McpProtocolSetup.IsStatelessProtocolVersion(protocolVersion))
        {
            result.TimeToLive ??= ttl;
            result.CacheScope = CacheScope.Private;
        }
        else
        {
            result.TimeToLive = null;
            result.CacheScope = null;
        }

        return result;
    }

    private static string ResolveMimeType(string relativePath) =>
        Path.GetExtension(relativePath).ToLowerInvariant() switch
        {
            ".md" => "text/markdown",
            ".json" => "application/json",
            ".txt" => "text/plain",
            ".yaml" or ".yml" => "application/yaml",
            _ => "application/octet-stream",
        };
}
