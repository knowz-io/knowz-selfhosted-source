using Knowz.MCP.Services;
using System.Text;
using System.Text.Json;
using Knowz.MCP.Middleware;
using Knowz.MCP.Services.Proxy;
using Knowz.MCP.Services.Session;

namespace Knowz.MCP.Endpoints;

public static class LegacySseEndpoints
{
    public static WebApplication MapLegacySseEndpoints(this WebApplication app)
    {
        // Legacy SSE endpoint - MCP 2024-11-05 spec compliant (keep for backwards compatibility).
        // OPS_ZeroDowntimeDeploys R17: the stream subscribes to the cross-copy relay so a /message POST
        // that lands on another MCP copy still reaches it, and the loop ends on ApplicationStopping so
        // the client reconnects to the surviving copy instead of holding this one's shutdown open.
        app.MapGet("/sse", async (
            HttpContext context,
            ISseConnectionManager connectionManager,
            ISseMessageRelay relay,
            IHostApplicationLifetime lifetime,
            ILoggerFactory loggerFactory) =>
        {
            var apiKey = context.GetApiKey();
            if (apiKey == null)
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" });
                return;
            }

            var sessionId = Guid.NewGuid().ToString();

            context.Response.Headers["Content-Type"] = "text/event-stream";
            context.Response.Headers["Cache-Control"] = "no-cache";
            context.Response.Headers["Connection"] = "keep-alive";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            var sandboxVaultId = context.GetSandboxVaultId();
            var connection = new SseConnection
            {
                ConnectionId = sessionId,
                ApiKey = context.Items[McpDelegatedOAuthClient.BindingItem] as string ?? apiKey,
                SandboxVaultId = sandboxVaultId,
                ResponseStream = context.Response.Body,
                LastActivity = DateTime.UtcNow
            };

            connectionManager.AddConnection(sessionId, connection);

            using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, lifetime.ApplicationStopping);
            var streamToken = streamLifetime.Token;
            IAsyncDisposable? subscription = null;

            // MCP 2024-11-05 spec: Send endpoint event with POST URL
            var scheme = context.Request.Headers["X-Forwarded-Proto"].FirstOrDefault()
                         ?? (context.Request.IsHttps ? "https" : "http");
            var host = context.Request.Headers["X-Forwarded-Host"].FirstOrDefault()
                       ?? context.Request.Host.ToString();
            var endpointUrl = string.IsNullOrWhiteSpace(sandboxVaultId)
                ? $"{scheme}://{host}/message?sessionId={sessionId}"
                : $"{scheme}://{host}/message?sessionId={sessionId}&vaultId={Uri.EscapeDataString(sandboxVaultId)}";

            try
            {
                var logger = loggerFactory.CreateLogger(typeof(LegacySseEndpoints));
                try
                {
                    subscription = await relay.SubscribeAsync(
                        sessionId,
                        connection.Owner,
                        sandboxVaultId,
                        (eventType, json) => connectionManager.SendSerializedAsync(sessionId, eventType, json, streamToken),
                        streamToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Redis unreachable: serve this stream locally only. /message POSTs that land on this
                    // copy still reach it; ones routed to another copy get 404 until Redis is back.
                    logger.LogWarning(ex,
                        "Cross-copy SSE relay unavailable for an SSE session; delivering locally only");
                }

                await connectionManager.SendSerializedAsync(sessionId, "endpoint", endpointUrl, streamToken);

                while (!streamToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), streamToken);
                    await connectionManager.SendKeepAliveAsync(sessionId, streamToken);
                    if (subscription != null)
                    {
                        await TryRefreshSessionMetadataAsync(relay, sessionId, connection.Owner, sandboxVaultId, logger, streamToken);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (subscription != null)
                    await subscription.DisposeAsync();
                connectionManager.RemoveConnection(sessionId);
            }
        });

        // Legacy message endpoint for SSE transport
        app.MapPost("/message", async (
            HttpContext context,
            ISseConnectionManager connectionManager,
            ISseMessageRelay relay,
            IMcpApiProxyService proxyService,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger(typeof(LegacySseEndpoints));
            var apiKey = context.GetApiKey();
            if (apiKey == null)
            {
                return Results.Unauthorized();
            }

            var sessionId = context.Request.Query["sessionId"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return Results.BadRequest(new { error = "Missing sessionId" });
            }

            // The stream may be held by this copy or (behind the round-robin router) by another one, and
            // only its owner may post to it. A stream owned by another key answers exactly like an unknown
            // session (404), so session ids cannot be probed. Checked BEFORE the tool call runs.
            var owner = SseStreamOwner.For(context.Items[McpDelegatedOAuthClient.BindingItem] as string ?? apiKey);
            var localConnection = connectionManager.GetConnection(sessionId);
            bool HeldLocally() => SseStreamOwner.Matches(localConnection?.Owner, owner);
            var requestSandboxVaultId = context.GetSandboxVaultId();

            if (HeldLocally())
            {
                var sessionSandboxVaultId = localConnection?.SandboxVaultId;
                if (!string.IsNullOrWhiteSpace(sessionSandboxVaultId))
                {
                    if (!string.IsNullOrWhiteSpace(requestSandboxVaultId)
                        && !string.Equals(requestSandboxVaultId.Trim(), sessionSandboxVaultId.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.Json(
                            new { error = "Conflicting vaultId for sandboxed SSE session", code = "sandbox_vault_violation" },
                            statusCode: StatusCodes.Status403Forbidden);
                    }

                    context.Items["SandboxVaultId"] = sessionSandboxVaultId.Trim();
                }
            }
            else
            {
                if (!await IsLiveOnAnyCopyAsync(relay, sessionId, owner, logger, context.RequestAborted))
                {
                    return Results.NotFound(new { error = "Session not found or expired" });
                }

                var (metadataLoaded, metadata) = await TryGetRemoteSessionMetadataAsync(
                    relay, sessionId, owner, logger, context.RequestAborted);
                if (!metadataLoaded || metadata is null)
                {
                    return Results.Json(
                        new { error = "Session sandbox metadata unavailable", code = "sandbox_metadata_unavailable" },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                if (!string.IsNullOrWhiteSpace(metadata.SandboxVaultId))
                {
                    if (!string.IsNullOrWhiteSpace(requestSandboxVaultId)
                        && !string.Equals(requestSandboxVaultId.Trim(), metadata.SandboxVaultId.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.Json(
                            new { error = "Conflicting vaultId for sandboxed SSE session", code = "sandbox_vault_violation" },
                            statusCode: StatusCodes.Status403Forbidden);
                    }

                    context.Items["SandboxVaultId"] = metadata.SandboxVaultId.Trim();
                }
            }

            JsonElement? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<JsonElement>();
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid JSON" });
            }

            if (request is not { ValueKind: JsonValueKind.Object } ||
                !request.Value.TryGetProperty("method", out var methodElement) ||
                methodElement.ValueKind != JsonValueKind.String)
            {
                return Results.BadRequest(new { error = "Invalid JSON-RPC message" });
            }

            var method = methodElement.GetString();
            var requestParams = request?.TryGetProperty("params", out var p) == true ? p : (JsonElement?)null;

            // B4-R3-02: Enforce strict MCP JSON-RPC method allowlist before accepting notifications or
            // forwarding to upstream proxy (prevents ../ path traversal and arbitrary API invocation).
            if (!McpApiProxyService.IsAllowedLegacySseMethod(method))
            {
                return Results.Json(
                    new
                    {
                        jsonrpc = "2.0",
                        error = new
                        {
                            code = -32601,
                            message = "Method not found"
                        }
                    },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // MCP_Protocol_2026_07_28 R7: a notification (no id: notifications/initialized, notifications/cancelled,
            // ...) gets no response and is not forwarded. The API has no route for them, so forwarding produced a
            // 404 upstream and a stray `id: null` message on the client's stream.
            if (!request.Value.TryGetProperty("id", out var idElement))
            {
                return Results.Accepted();
            }

            // JSON-RPC ids are strings, numbers or null. Reject anything else BEFORE the tool runs; a valid id is
            // echoed back exactly as sent (a fractional id used to throw in GetInt64 after the call had run).
            if (idElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
            {
                return Results.BadRequest(new { error = "Invalid JSON-RPC id" });
            }

            // Non-ping requests with an id must be on the upstream proxy method allowlist (rejects e.g. notifications/* sent with an id).
            if (!string.Equals(method, "ping", StringComparison.Ordinal) &&
                !McpApiProxyService.IsAllowedProxyMethod(method))
            {
                return Results.Json(
                    new
                    {
                        jsonrpc = "2.0",
                        id = idElement.Clone(),
                        error = new
                        {
                            code = -32601,
                            message = "Method not found"
                        }
                    },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // ping is part of every handshake-era revision and needs no backend: answer it here.
            object response;
            try
            {
                object? result = string.Equals(method, "ping", StringComparison.Ordinal)
                    ? new { }
                    : await proxyService.ProxyRequestAsync<JsonElement?, object>(
                        method ?? "",
                        requestParams,
                        apiKey,
                        context.RequestAborted);

                response = new
                {
                    jsonrpc = "2.0",
                    id = idElement.Clone(),
                    result
                };
            }
            catch (McpProxyException ex)
            {
                var formatted = McpTransportErrors.FormatProxyError(ex, method ?? "request", context.TraceIdentifier);
                logger.LogWarning(
                    ex,
                    "Legacy SSE method {Method} failed with HTTP {StatusCode} (CorrelationId={CorrelationId}, ErrorCode={ErrorCode}, RetryAfter={RetryAfterSeconds}): {Error}",
                    method ?? "(unknown)",
                    formatted.StatusCode,
                    formatted.CorrelationId ?? "(none)",
                    formatted.ErrorCode ?? "(none)",
                    formatted.RetryAfterSeconds,
                    formatted.Message);

                response = new
                {
                    jsonrpc = "2.0",
                    id = idElement.Clone(),
                    error = new
                    {
                        code = -32000,
                        message = formatted.Message,
                        data = formatted.ToJsonRpcErrorData()
                    }
                };
            }
            catch (TimeoutException ex)
            {
                var formatted = McpTransportErrors.FormatTimeoutError(method ?? "request", context.TraceIdentifier);
                logger.LogError(ex, "Legacy SSE method {Method} timed out waiting for Knowz API", method ?? "(unknown)");

                response = new
                {
                    jsonrpc = "2.0",
                    id = idElement.Clone(),
                    error = new
                    {
                        code = -32000,
                        message = formatted.Message,
                        data = formatted.ToJsonRpcErrorData()
                    }
                };
            }
            catch (HttpRequestException ex)
            {
                var formatted = McpTransportErrors.FormatUnreachableError(method ?? "request", context.TraceIdentifier);
                logger.LogError(ex, "Legacy SSE method {Method} failed because Knowz API was unreachable", method ?? "(unknown)");

                response = new
                {
                    jsonrpc = "2.0",
                    id = idElement.Clone(),
                    error = new
                    {
                        code = -32000,
                        message = formatted.Message,
                        data = formatted.ToJsonRpcErrorData()
                    }
                };
            }

            // Residual window: if the stream closes (client gone, holder copy stopping) between the check
            // above and this delivery, the tool call has run but its response is dropped and the client gets
            // 404. A client that retries re-runs the call: execution is at-least-once, as before this change
            // for a stream dropped mid-call.
            var json = JsonSerializer.Serialize(response);
            if (HeldLocally())
            {
                await connectionManager.SendSerializedAsync(sessionId, "message", json);
                return Results.Accepted();
            }

            return await PublishToAnyCopyAsync(relay, sessionId, owner, json, logger, context.RequestAborted)
                ? Results.Accepted()
                : Results.NotFound(new { error = "Session not found or expired" });
        });

        return app;
    }

    // Redis errors degrade to local-only delivery (404 for streams held elsewhere), never a 500.
    private static async Task<bool> IsLiveOnAnyCopyAsync(
        ISseMessageRelay relay, string sessionId, string owner, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return await relay.IsSessionLiveAsync(sessionId, owner, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Cross-copy SSE relay unavailable checking an SSE session; local streams only");
            return false;
        }
    }

    private static async Task<(bool Loaded, SseSessionMetadata? Metadata)> TryGetRemoteSessionMetadataAsync(
        ISseMessageRelay relay, string sessionId, string owner, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await relay.GetSessionMetadataAsync(sessionId, owner, cancellationToken);
            return (true, metadata);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Cross-copy SSE session metadata unavailable; failing closed");
            return (false, null);
        }
    }

    private static async Task TryRefreshSessionMetadataAsync(
        ISseMessageRelay relay, string sessionId, string owner, string? sandboxVaultId, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await relay.RefreshSessionMetadataAsync(sessionId, owner, sandboxVaultId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to refresh cross-copy SSE session metadata TTL");
        }
    }

    private static async Task<bool> PublishToAnyCopyAsync(
        ISseMessageRelay relay, string sessionId, string owner, string json, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return await relay.PublishAsync(sessionId, owner, "message", json, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Cross-copy SSE relay unavailable delivering to an SSE session");
            return false;
        }
    }
}
