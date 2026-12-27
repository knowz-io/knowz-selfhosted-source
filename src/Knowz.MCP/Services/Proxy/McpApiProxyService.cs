using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Knowz.MCP.Middleware;

namespace Knowz.MCP.Services.Proxy;

public class McpApiProxyService : IMcpApiProxyService
{
    public const string SandboxVaultIdHeaderName = "X-Knowz-Mcp-Sandbox-Vault-Id";

    private static readonly HashSet<string> AllowedProxyMethods = new(StringComparer.Ordinal)
    {
        "initialize",
        "tools/list",
        "tools/call",
        "resources/list",
        "resources/read",
        "resources/templates/list",
        "prompts/list",
        "prompts/get"
    };

    private static readonly HashSet<string> AllowedLegacySseMethods = new(StringComparer.Ordinal)
    {
        "initialize",
        "notifications/initialized",
        "notifications/cancelled",
        "ping",
        "tools/list",
        "tools/call",
        "resources/list",
        "resources/read",
        "resources/templates/list",
        "prompts/list",
        "prompts/get"
    };

    public static bool IsAllowedProxyMethod(string? method) =>
        IsSafeMethodToken(method) && AllowedProxyMethods.Contains(method!);

    public static bool IsAllowedLegacySseMethod(string? method) =>
        IsSafeMethodToken(method) && AllowedLegacySseMethods.Contains(method!);

    private static bool IsSafeMethodToken(string? method)
    {
        if (string.IsNullOrWhiteSpace(method))
            return false;

        if (method.Contains("..", StringComparison.Ordinal))
            return false;

        if (method.IndexOfAny(['?', '#', '\\', '%']) >= 0)
            return false;

        if (method.StartsWith('/') || method.EndsWith('/'))
            return false;

        foreach (var ch in method)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                return false;
        }

        return true;
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<McpApiProxyService> _logger;
    private readonly IHttpContextAccessor? _httpContextAccessor;

    public McpApiProxyService(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<McpApiProxyService> logger,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;

        var baseUrl = _configuration["Knowz:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("Configuration 'Knowz:BaseUrl' is required");
        }
    }

    public async Task<TResponse?> ProxyRequestAsync<TRequest, TResponse>(
        string method,
        TRequest? request,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedProxyMethod(method))
        {
            _logger.LogWarning("Rejected disallowed MCP proxy method");
            throw new McpProxyException(
                "Disallowed MCP JSON-RPC method",
                StatusCodes.Status400BadRequest,
                """{"jsonrpc":"2.0","error":{"code":-32601,"message":"Method not found"}}""");
        }

        var client = _httpClientFactory.CreateClient("McpApiClient");
        var baseUrl = _configuration["Knowz:BaseUrl"]!.TrimEnd('/');
        var url = $"{baseUrl}/api/v1/mcp/{method}";

        _logger.LogInformation("Proxying MCP request: {Method} to {Url}", method, url);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);


        var outboundCorrelationId = _httpContextAccessor?.HttpContext?.TraceIdentifier;
        if (!string.IsNullOrWhiteSpace(outboundCorrelationId))
        {
            httpRequest.Headers.TryAddWithoutValidation("X-Correlation-Id", outboundCorrelationId);
        }

        var sandboxVaultId = _httpContextAccessor?.HttpContext?.GetSandboxVaultId();
        if (!string.IsNullOrWhiteSpace(sandboxVaultId))
        {
            httpRequest.Headers.TryAddWithoutValidation(SandboxVaultIdHeaderName, sandboxVaultId.Trim());
        }

        var json = request switch
        {
            null => "{}",
            JsonElement elem when elem.ValueKind == JsonValueKind.Null || elem.ValueKind == JsonValueKind.Undefined => "{}",
            _ => JsonSerializer.Serialize(request)
        };
        httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (McpDelegatedOAuthClient.IsEnabled(_configuration) && McpDelegatedOAuthClient.HasTokenShape(apiKey, McpDelegatedOAuthClient.AccessPrefix))
        {
            var serviceKey = _configuration["MCP:ServiceKey"] ?? throw new InvalidOperationException("MCP:ServiceKey is required");
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var nonce = Guid.NewGuid().ToString("N");
            var uri = httpRequest.RequestUri!;
            var proof = SignDelegatedRequest(serviceKey, apiKey, httpRequest.Method.Method, uri.AbsolutePath, uri.Query,
                sandboxVaultId?.Trim() ?? string.Empty, McpDelegatedOAuthClient.Digest(json), timestamp, nonce);
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("McpDelegated", apiKey);
            httpRequest.Headers.Add("X-Knowz-Mcp-Proof", proof);
            httpRequest.Headers.Add("X-Knowz-Mcp-Timestamp", timestamp);
            httpRequest.Headers.Add("X-Knowz-Mcp-Nonce", nonce);
        }
        else
        {
            httpRequest.Headers.Add("X-Api-Key", apiKey);
        }


        try
        {
            using var response = await client.SendAsync(httpRequest, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var retryAfterSeconds = TryReadRetryAfterSeconds(response);
                var responseCorrelationId = TryReadCorrelationId(response) ?? outboundCorrelationId;

                _logger.LogWarning(
                    "MCP proxy request failed: {StatusCode} (CorrelationId={CorrelationId}, RetryAfter={RetryAfterSeconds}) - {Body}",
                    response.StatusCode,
                    responseCorrelationId ?? "(none)",
                    retryAfterSeconds,
                    errorBody);

                throw new McpProxyException(
                    $"API request failed with status {response.StatusCode}",
                    (int)response.StatusCode,
                    errorBody,
                    retryAfterSeconds,
                    responseCorrelationId);
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return default;
            }

            return JsonSerializer.Deserialize<TResponse>(responseBody, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            _logger.LogError(ex, "MCP proxy request timed out: {Method}", method);
            throw new TimeoutException($"Request to {method} timed out", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "MCP proxy request failed: {Method}", method);
            throw;
        }
    }

    // Keep this versioned wire format in lockstep with McpDelegatedAuthenticationHandler.Sign.
    internal static string SignDelegatedRequest(string serviceKey, string access, string method, string path, string query,
        string sandbox, string bodyDigest, string timestamp, string nonce)
    {
        var message = string.Join('\n', "knowz-mcp-delegated-request-v2", method, path, query, sandbox,
            McpDelegatedOAuthClient.Digest(access), bodyDigest, timestamp, nonce);
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(serviceKey), Encoding.UTF8.GetBytes(message)));
    }

    private static int? TryReadRetryAfterSeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            var seconds = (int)Math.Ceiling(delta.TotalSeconds);
            return seconds > 0 ? seconds : null;
        }

        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            var raw = values.FirstOrDefault()?.Trim();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                return parsed;
            }
        }

        return null;
    }

    private static string? TryReadCorrelationId(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Correlation-Id", out var values))
        {
            var correlationId = values.FirstOrDefault()?.Trim();
            if (!string.IsNullOrWhiteSpace(correlationId))
            {
                return correlationId;
            }
        }

        return null;
    }
}
