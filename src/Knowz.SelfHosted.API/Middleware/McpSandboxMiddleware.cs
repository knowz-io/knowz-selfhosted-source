using System.Security.Cryptography;
using System.Text;
using Knowz.SelfHosted.Application.Interfaces;

namespace Knowz.SelfHosted.API.Middleware;

/// <summary>
/// Reads and enforces the internal <c>X-Knowz-Mcp-Sandbox-Vault-Id</c> header forwarded
/// by <c>Knowz.MCP</c> when a connection is pinned to a single vault (<c>?vaultId=...</c>).
///
/// Trust model (fail-closed):
/// 1. The header is accepted ONLY when accompanied by a valid <c>X-Service-Key</c>
///    matching <c>MCP:ServiceKey</c> (constant-time comparison). Direct callers cannot
///    spoof or probe the sandbox header (403 Forbidden).
/// 2. The header value must parse to a single non-empty, non-<see cref="Guid.Empty"/>
///    GUID (400 Bad Request on empty, malformed, or conflicting duplicate headers).
/// </summary>
public sealed class McpSandboxMiddleware
{
    public const string SandboxVaultIdHeaderName = "X-Knowz-Mcp-Sandbox-Vault-Id";
    public const string ServiceKeyHeaderName = "X-Service-Key";
    public const string SandboxVaultIdItemKey = "SandboxVaultId";

    private readonly RequestDelegate _next;
    private readonly IConfiguration _configuration;
    private readonly ILogger<McpSandboxMiddleware> _logger;

    public McpSandboxMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        ILogger<McpSandboxMiddleware> logger)
    {
        _next = next;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, IMcpSandboxContext sandboxContext)
    {
        if (!context.Request.Headers.TryGetValue(SandboxVaultIdHeaderName, out var rawHeaderValues))
        {
            await _next(context);
            return;
        }

        if (!ValidateServiceKey(context, _configuration))
        {
            _logger.LogWarning(
                "McpSandboxMiddleware: rejected {Header} without valid {ServiceKeyHeader} on {Path}",
                SandboxVaultIdHeaderName, ServiceKeyHeaderName, context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(
                new { error = "Forbidden: X-Knowz-Mcp-Sandbox-Vault-Id requires a valid internal MCP service key." },
                context.RequestAborted);
            return;
        }

        var tokens = rawHeaderValues
            .SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.None))
            .Select(v => v.Trim())
            .ToList();

        if (tokens.Count == 0 || tokens.Any(string.IsNullOrWhiteSpace))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new { error = $"Invalid {SandboxVaultIdHeaderName} header: must be a non-empty GUID." },
                context.RequestAborted);
            return;
        }

        Guid? parsedVaultId = null;
        foreach (var token in tokens)
        {
            if (!Guid.TryParse(token, out var candidate) || candidate == Guid.Empty)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(
                    new { error = $"Invalid {SandboxVaultIdHeaderName} header: must be a valid non-empty GUID." },
                    context.RequestAborted);
                return;
            }

            if (parsedVaultId.HasValue && parsedVaultId.Value != candidate)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(
                    new { error = $"Conflicting {SandboxVaultIdHeaderName} header values are not permitted." },
                    context.RequestAborted);
                return;
            }

            parsedVaultId = candidate;
        }

        sandboxContext.SandboxVaultId = parsedVaultId!.Value;
        context.Items[SandboxVaultIdItemKey] = parsedVaultId.Value;

        await _next(context);
    }

    private static bool ValidateServiceKey(HttpContext context, IConfiguration configuration)
    {
        var expectedKey = configuration["MCP:ServiceKey"];
        var providedKey = context.Request.Headers[ServiceKeyHeaderName].FirstOrDefault();

        if (string.IsNullOrEmpty(expectedKey) || string.IsNullOrEmpty(providedKey))
            return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expectedKey);
        var providedBytes = Encoding.UTF8.GetBytes(providedKey);

        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }
}
