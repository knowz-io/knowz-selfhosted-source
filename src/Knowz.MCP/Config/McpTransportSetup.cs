using Knowz.MCP.Services;
using Knowz.MCP.Services.Session;
using ModelContextProtocol.AspNetCore;

namespace Knowz.MCP.Config;

/// <summary>
/// Streamable HTTP transport settings for <c>MapMcp("/mcp")</c>.
/// </summary>
public static class McpTransportSetup
{
    /// <summary>
    /// OPS_ZeroDowntimeDeploys R17: session mode is set explicitly to <see cref="HttpServerSessionMode.Stateless"/>
    /// (also the SDK 2.x default). Production runs two MCP copies behind round-robin Caddy with no
    /// affinity, so the SDK must keep no per-copy session: every POST is served on its own and the app's
    /// own session id (<c>Mcp-Session-Id</c> header / <c>mcp_session</c> cookie) maps to the API key in the
    /// shared store (Redis). Knowz tools never call the client (no sampling/elicitation/roots), so nothing
    /// is lost; GET/DELETE on /mcp return 405.
    /// </summary>
    public static void Configure(HttpServerTransportOptions options)
    {
        options.SessionMode = HttpServerSessionMode.Stateless;

        // IdleTimeout (was 7 days) only applies to stateful sessions and is obsolete in SDK 2.x; the app
        // session lifetime is MCP_SESSION_TIMEOUT_HOURS in the shared store.

        // Stateless: invoked once per request. Stores the API key under the app session id so the next
        // request (on any copy) can authenticate by session id alone.
        options.RunSessionHandler = async (context, server, cancellationToken) =>
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(McpTransportSetup));
            var sessionStore = context.RequestServices.GetRequiredService<IMcpSessionStore>();
            var sessionTracker = context.RequestServices.GetRequiredService<IActiveSessionTracker>();
            var apiKey = context.Items["ApiKey"] as string;

            // MCP 2026-07-28: no sessions. The request authenticated with its own credentials (middleware);
            // minting an app session id here would write a 30-day Redis key per request and echo a header
            // the revision removed. Serve the request and stop.
            if (McpProtocolSetup.IsStatelessProtocolRequest(context))
            {
                if (string.IsNullOrWhiteSpace(apiKey))
                    logger.LogWarning("MCP 2026-07-28 request served without authentication");
                await server.RunAsync(cancellationToken);
                return;
            }

            var sessionId = ResolveSessionId(context);
            var sandboxVaultId = context.Items["SandboxVaultId"] as string;
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                // Never re-bind a session id that belongs to another key: issue a fresh one instead.
                // Persist the session's immutable SandboxVaultId alongside the API key.
                var binding = context.Items[McpDelegatedOAuthClient.BindingItem] as string ?? apiKey;
                sessionId = McpSessionBinding.BindOrRotate(sessionStore, sessionId, binding, sandboxVaultId)!;
            }

            // In-flight handshake requests per session id (session metrics only; the middleware strips
            // Mcp-Session-Id unconditionally, so this no longer gates anything).
            sessionTracker.Track(sessionId);

            // Store session ID in HttpContext for tool access
            context.Items["McpSessionId"] = sessionId;

            // API key already stored under sessionId by BindOrRotate for cross-request access
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                // Cookie fallback for clients that don't send Mcp-Session-Id on subsequent requests
                context.Response.Cookies.Append("mcp_session", sessionId, new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.None, // Required for cross-origin MCP clients
                    MaxAge = OAuthService.SessionCookieMaxAge
                });

                logger.LogDebug("MCP session request with authenticated user");
            }
            else
            {
                logger.LogWarning("MCP session started without authentication");
            }

            try
            {
                await server.RunAsync(cancellationToken);
            }
            finally
            {
                sessionTracker.Remove(sessionId);
            }
        };
    }

    /// <summary>
    /// The session id the client already holds wins: <c>McpAuthMiddleware</c> puts the header/cookie value
    /// in <c>Items["McpSessionId"]</c> (and always strips the header, which the stateless SDK would reject). Minting a new id
    /// per request would orphan a 30-day Redis session key on every call.
    /// </summary>
    internal static string ResolveSessionId(HttpContext context) =>
        (context.Items["McpSessionId"] as string).NullIfWhiteSpace()
        ?? context.Request.Headers["Mcp-Session-Id"].FirstOrDefault().NullIfWhiteSpace()
        ?? context.Response.Headers["Mcp-Session-Id"].FirstOrDefault().NullIfWhiteSpace()
        ?? Guid.NewGuid().ToString();

    private static string? NullIfWhiteSpace(this string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// Defensive: ensure Mcp-Session-Id is in response headers for clients that need it. In stateless mode
    /// the SDK never sets it, so this is how clients learn the app session id.
    /// </summary>
    public static IApplicationBuilder UseMcpSessionIdEcho(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                if (context.Items.TryGetValue("McpSessionId", out var sid) && sid != null)
                {
                    if (!context.Response.Headers.ContainsKey("Mcp-Session-Id"))
                        context.Response.Headers["Mcp-Session-Id"] = sid.ToString();
                }
                return Task.CompletedTask;
            });
            await next();
        });
}
