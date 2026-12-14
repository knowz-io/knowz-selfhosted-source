using System.Globalization;
using System.Text;
using System.Text.Json;
using Knowz.MCP.Middleware;

namespace Knowz.MCP.Services.Proxy;

public class McpApiProxyService : IMcpApiProxyService
{
    public const string SandboxVaultIdHeaderName = "X-Knowz-Mcp-Sandbox-Vault-Id";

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
        var client = _httpClientFactory.CreateClient("McpApiClient");
        var baseUrl = _configuration["Knowz:BaseUrl"];
        var url = $"{baseUrl}/api/v1/mcp/{method}";

        _logger.LogInformation("Proxying MCP request: {Method} to {Url}", method, url);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Add("X-Api-Key", apiKey);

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
