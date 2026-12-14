using System.Text.Json;
using Knowz.MCP.Middleware;

namespace Knowz.MCP.Services.Proxy;

/// <summary>
/// Proxy mode tool backend: forwards tool calls to the Knowz Platform API.
/// Wraps the existing McpApiProxyService.
/// </summary>
public class ProxyToolBackend : IToolBackend
{
    private readonly IMcpApiProxyService _proxyService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<ProxyToolBackend> _logger;

    public ProxyToolBackend(
        IMcpApiProxyService proxyService,
        IHttpContextAccessor httpContextAccessor,
        ILogger<ProxyToolBackend> logger)
    {
        _proxyService = proxyService;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    private readonly record struct ParsedErrorDetails(
        string? Error,
        string? Code,
        int? RetryAfterSeconds,
        string? TraceId);

    internal sealed record ProxyFormattedError(
        string Message,
        int StatusCode,
        string? ErrorCode,
        int? RetryAfterSeconds,
        string? CorrelationId)
    {
        public Dictionary<string, object> ToToolPayload()
        {
            var payload = new Dictionary<string, object>
            {
                ["error"] = Message,
                ["statusCode"] = StatusCode
            };
            if (ErrorCode is not null)
            {
                payload["code"] = ErrorCode;
            }
            if (RetryAfterSeconds is > 0)
            {
                payload["retryAfterSeconds"] = RetryAfterSeconds.Value;
            }
            if (StatusCode >= 500 && !string.IsNullOrWhiteSpace(CorrelationId))
            {
                payload["correlationId"] = CorrelationId;
            }
            return payload;
        }

        public Dictionary<string, object> ToJsonRpcErrorData()
        {
            var data = new Dictionary<string, object>
            {
                ["statusCode"] = StatusCode
            };
            if (ErrorCode is not null)
            {
                data["code"] = ErrorCode;
            }
            if (RetryAfterSeconds is > 0)
            {
                data["retryAfterSeconds"] = RetryAfterSeconds.Value;
            }
            if (StatusCode >= 500 && !string.IsNullOrWhiteSpace(CorrelationId))
            {
                data["correlationId"] = CorrelationId;
            }
            return data;
        }
    }

    internal static ProxyFormattedError FormatProxyError(
        McpProxyException ex,
        string operationName,
        string? fallbackCorrelationId = null)
    {
        // Prefer the API's own envelope copy (ApiResponse.Fail puts it in errors[0]; Code carries the
        // frozen machine code, e.g. AI_UPGRADE_REQUIRED for a plan without AI chat; ProblemDetails
        // carries nested JSON inside detail for MCP 429 concurrency gates) so callers see actionable
        // messages, retry delays, and correlation IDs instead of generic transport failures.
        var details = TryReadErrorDetails(ex.ResponseBody);
        var effectiveRetryAfter = details.RetryAfterSeconds ?? ex.RetryAfterSeconds;
        var effectiveCorrelationId = !string.IsNullOrWhiteSpace(ex.CorrelationId)
            ? ex.CorrelationId
            : !string.IsNullOrWhiteSpace(details.TraceId)
                ? details.TraceId
                : fallbackCorrelationId;

        var errorMessage = ex.StatusCode switch
        {
            401 => "Authentication failed — API key is invalid or expired. Check your MCP server configuration.",
            402 => details.Error ?? "This plan does not include AI chat. Upgrade the Knowz plan (Settings → Plan) to use AI tools.",
            403 => details.Error ?? "Access denied — your API key does not have permission for this operation.",
            404 => $"Tool '{operationName}' not found on the Knowz API.",
            429 => details.Error ?? "Rate limited — too many requests. Please wait and try again.",
            >= 500 => $"Knowz API server error (HTTP {ex.StatusCode}). The service may be temporarily unavailable.",
            _ => details.Error ?? $"Knowz API request failed (HTTP {ex.StatusCode})."
        };

        return new ProxyFormattedError(
            errorMessage,
            ex.StatusCode,
            details.Code,
            effectiveRetryAfter,
            string.IsNullOrWhiteSpace(effectiveCorrelationId) ? null : effectiveCorrelationId);
    }

    internal static ProxyFormattedError FormatTimeoutError(string operationName, string? correlationId)
        => new(
            $"Knowz API request timed out while executing '{operationName}'. Please try again.",
            504,
            ErrorCode: null,
            RetryAfterSeconds: null,
            CorrelationId: string.IsNullOrWhiteSpace(correlationId) ? null : correlationId);

    internal static ProxyFormattedError FormatUnreachableError(string operationName, string? correlationId)
        => new(
            $"Knowz API is temporarily unreachable while executing '{operationName}'. Please try again.",
            502,
            ErrorCode: null,
            RetryAfterSeconds: null,
            CorrelationId: string.IsNullOrWhiteSpace(correlationId) ? null : correlationId);

    /// <summary>
    /// Reads error copy, machine code, retryAfterSeconds, and traceId from either an ApiResponse
    /// envelope (<c>errors[0]</c>, <c>message</c>, <c>code</c>) or an RFC 7807 ProblemDetails payload
    /// (<c>title</c>, <c>detail</c>, including nested JSON inside <c>detail</c>, and <c>traceId</c>).
    /// Never throws on malformed or non-object JSON.
    /// </summary>
    private static ParsedErrorDetails TryReadErrorDetails(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return default;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return default;
            return ExtractErrorDetails(doc.RootElement, allowNestedDetail: true);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // JsonException: not JSON. InvalidOperationException: valid JSON with an unexpected element kind
            // (e.g. errors[0] is a number). Both mean "no envelope copy" — never escape the proxy error handler.
            return default;
        }
    }

    private static ParsedErrorDetails ExtractErrorDetails(JsonElement root, bool allowNestedDetail)
    {
        string? error = null;
        string? code = null;
        int? retryAfterSeconds = null;
        string? traceId = null;

        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
            && errors[0].ValueKind == JsonValueKind.String)
        {
            error = errors[0].GetString();
        }

        if (string.IsNullOrWhiteSpace(error)
            && root.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String)
        {
            error = message.GetString();
        }

        if (root.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
        {
            code = codeElement.GetString();
        }

        // Some tool envelopes (e.g. mcp.search_concurrency_exceeded) put the machine code in "error"
        // alongside a human-readable "message".
        if (string.IsNullOrWhiteSpace(code)
            && root.TryGetProperty("error", out var errorField)
            && errorField.ValueKind == JsonValueKind.String)
        {
            var rawErrorField = errorField.GetString();
            if (!string.IsNullOrWhiteSpace(error))
            {
                code = rawErrorField;
            }
            else
            {
                error = rawErrorField;
            }
        }

        if (root.TryGetProperty("retryAfterSeconds", out var retryEl)
            && retryEl.ValueKind == JsonValueKind.Number
            && retryEl.TryGetInt32(out var retryVal)
            && retryVal > 0)
        {
            retryAfterSeconds = retryVal;
        }

        if (root.TryGetProperty("traceId", out var traceEl) && traceEl.ValueKind == JsonValueKind.String)
        {
            traceId = traceEl.GetString();
        }
        else if (root.TryGetProperty("correlationId", out var corrEl) && corrEl.ValueKind == JsonValueKind.String)
        {
            traceId = corrEl.GetString();
        }

        if (root.TryGetProperty("detail", out var detailEl) && detailEl.ValueKind == JsonValueKind.String)
        {
            var detailText = detailEl.GetString();
            if (!string.IsNullOrWhiteSpace(detailText))
            {
                var parsedNested = false;
                if (allowNestedDetail && detailText.TrimStart().StartsWith('{'))
                {
                    try
                    {
                        using var nestedDoc = JsonDocument.Parse(detailText);
                        if (nestedDoc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            var nested = ExtractErrorDetails(nestedDoc.RootElement, allowNestedDetail: false);
                            error ??= nested.Error;
                            code ??= nested.Code;
                            retryAfterSeconds ??= nested.RetryAfterSeconds;
                            traceId ??= nested.TraceId;
                            parsedNested = true;
                        }
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                    {
                        // Detail looked like JSON but isn't valid JSON; fall through to raw detail text.
                    }
                }

                if (!parsedNested && string.IsNullOrWhiteSpace(error))
                {
                    error = detailText;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(error)
            && root.TryGetProperty("title", out var titleEl)
            && titleEl.ValueKind == JsonValueKind.String)
        {
            error = titleEl.GetString();
        }

        return new ParsedErrorDetails(
            string.IsNullOrWhiteSpace(error) ? null : error,
            string.IsNullOrWhiteSpace(code) ? null : code,
            retryAfterSeconds,
            string.IsNullOrWhiteSpace(traceId) ? null : traceId);
    }

    public async Task<string> ExecuteToolAsync(
        string toolName,
        Dictionary<string, object> arguments,
        CancellationToken cancellationToken = default)
    {
        var context = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HttpContext available");

        var apiKey = context.Items["ApiKey"] as string
            ?? throw new InvalidOperationException("No API key available for proxy mode");

        _logger.LogInformation("ProxyToolBackend: Forwarding tool {ToolName} to Knowz API", toolName);

        try
        {
            var payload = new Dictionary<string, object>
            {
                ["name"] = toolName,
                ["arguments"] = arguments
            };

            var sandboxVaultId = context.GetSandboxVaultId();
            if (!string.IsNullOrWhiteSpace(sandboxVaultId))
            {
                payload["sandboxVaultId"] = sandboxVaultId.Trim();
            }

            var result = await _proxyService.ProxyRequestAsync<Dictionary<string, object>, object>(
                $"tools/call",
                payload,
                apiKey,
                cancellationToken);

            if (TryExtractToolText(result, out var toolText))
            {
                return toolText;
            }

            return result != null
                ? JsonSerializer.Serialize(result)
                : "{}";
        }
        catch (McpProxyException ex)
        {
            var formatted = FormatProxyError(ex, toolName, context.TraceIdentifier);

            _logger.LogWarning(
                ex,
                "ProxyToolBackend: Tool {ToolName} failed with HTTP {StatusCode} (CorrelationId={CorrelationId}, ErrorCode={ErrorCode}, RetryAfter={RetryAfterSeconds}): {Error}",
                toolName,
                formatted.StatusCode,
                formatted.CorrelationId ?? "(none)",
                formatted.ErrorCode ?? "(none)",
                formatted.RetryAfterSeconds,
                formatted.Message);

            return JsonSerializer.Serialize(formatted.ToToolPayload());
        }
        catch (TimeoutException ex)
        {
            var formatted = FormatTimeoutError(toolName, context.TraceIdentifier);
            _logger.LogError(ex, "ProxyToolBackend: Tool {ToolName} timed out waiting for Knowz API", toolName);
            return JsonSerializer.Serialize(formatted.ToToolPayload());
        }
        catch (HttpRequestException ex)
        {
            var formatted = FormatUnreachableError(toolName, context.TraceIdentifier);
            _logger.LogError(ex, "ProxyToolBackend: Tool {ToolName} failed because Knowz API was unreachable", toolName);
            return JsonSerializer.Serialize(formatted.ToToolPayload());
        }
    }

    private static bool TryExtractToolText(object? result, out string toolText)
    {
        toolText = string.Empty;
        if (result is not JsonElement element || element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!element.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array ||
            content.GetArrayLength() == 0)
        {
            return false;
        }

        var first = content[0];
        if (first.ValueKind != JsonValueKind.Object ||
            !first.TryGetProperty("text", out var textElement) ||
            textElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = textElement.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        toolText = text;
        return true;
    }
}
