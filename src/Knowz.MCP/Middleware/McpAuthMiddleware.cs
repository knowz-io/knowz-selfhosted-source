using Knowz.MCP.Services;
using Knowz.MCP.Services.Session;

namespace Knowz.MCP.Middleware;

public class McpAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<McpAuthMiddleware> _logger;
    private readonly IConfiguration _configuration;

    public McpAuthMiddleware(
        RequestDelegate next,
        ILogger<McpAuthMiddleware> logger,
        IConfiguration configuration)
    {
        _next = next;
        _logger = logger;
        _configuration = configuration;
    }

    public async Task InvokeAsync(HttpContext context, IMcpSessionStore sessionStore)
    {
        // Skip auth for public endpoints
        if (context.Request.Path.StartsWithSegments("/health") ||
            context.Request.Path.StartsWithSegments("/healthz") ||
            context.Request.Path.StartsWithSegments("/.well-known"))
        {
            await _next(context);
            return;
        }

        // OAuth endpoints pass through
        if (context.Request.Path.StartsWithSegments("/oauth"))
        {
            await _next(context);
            return;
        }

        await HandleProxyModeAuth(context, sessionStore);
    }

    /// <summary>
    /// Proxy mode auth: extract API key and validate format.
    /// </summary>
    private async Task HandleProxyModeAuth(HttpContext context, IMcpSessionStore sessionStore)
    {
        // MCP Streamable HTTP endpoint - require auth per MCP spec (RFC 9728)
        if (context.Request.Path.StartsWithSegments("/mcp"))
        {
            SessionViolation? sessionViolation;
            try
            {
                sessionViolation = await ExtractApiKeyForProxyAsync(context, sessionStore);
            }
            catch (SessionStoreUnavailableException)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = SessionStoreUnavailableMiddleware.RetryAfterSeconds.ToString();
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "temporarily_unavailable",
                    error_description = "The MCP session store is briefly unavailable. Retry shortly; your sign-in is still valid."
                });
                return;
            }

            if (sessionViolation is not null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = sessionViolation.Message,
                    code = sessionViolation.Code
                });
                return;
            }

            // If no valid API key was resolved, return 401 with WWW-Authenticate
            // to trigger the MCP OAuth flow in compliant clients (Claude Code, mcp-remote, etc.)
            if (context.Items["ApiKey"] is not string)
            {
                var mcpSessionId = context.Request.Headers["Mcp-Session-Id"].FirstOrDefault();
                var cookieSession = context.Request.Cookies["mcp_session"];
                var hasAuthHeader = !string.IsNullOrEmpty(context.Request.Headers["Authorization"].FirstOrDefault());

                // Determine the most likely cause to help users self-diagnose
                string diagnosticHint;
                if (!string.IsNullOrEmpty(mcpSessionId) || !string.IsNullOrEmpty(cookieSession))
                {
                    // Had a session but API key not found — session expired or server restarted
                    diagnosticHint = "MCP session was found but the associated API key has expired or was lost (server restart). " +
                                     "Re-authenticate by running the MCP login flow again.";
                    _logger.LogWarning(
                        "Auth failed on /mcp: session found (header={SessionHeaderPresence}, cookie={SessionCookiePresence}) but no API key in store. " +
                        "Likely cause: server restart or session expiry.",
                        DescribePresence(mcpSessionId), DescribePresence(cookieSession));
                }
                else if (hasAuthHeader)
                {
                    // Sent an auth header but it wasn't a valid Knowz key format
                    diagnosticHint = "Authorization header was provided but did not contain a valid Knowz API key. " +
                                     "Ensure the Bearer token is a valid API key (starting with kz_, ukz_, or ksh_).";
                    _logger.LogWarning("Auth failed on /mcp: Authorization header present but no valid Knowz API key extracted.");
                }
                else
                {
                    // No session, no auth header — first-time or client not sending credentials
                    diagnosticHint = "No authentication credentials found. Complete the MCP OAuth login flow first.";
                    _logger.LogWarning("Auth failed on /mcp: no session ID, no auth header, no fallback available.");
                }

                var baseUrl = Helpers.ApiKeyValidator.GetBaseUrl(context);
                context.Response.StatusCode = 401;
                // RFC 9728: the metadata URL for a resource identifier with a path component
                // ("{baseUrl}/mcp") inserts the well-known segment before that path. The root
                // form is still served as a compatibility alias, but new clients converge here.
                context.Response.Headers["WWW-Authenticate"] =
                    $"Bearer resource_metadata=\"{baseUrl}/.well-known/oauth-protected-resource/mcp\"";
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "unauthorized",
                    error_description = diagnosticHint
                });
                return;
            }

            await _next(context);
            return;
        }

        // Legacy SSE transport
        if (context.Request.Path.StartsWithSegments("/sse") ||
            context.Request.Path.StartsWithSegments("/message"))
        {
            SessionViolation? sseViolation;
            try
            {
                sseViolation = await ExtractApiKeyForProxyAsync(context, sessionStore);
            }
            catch (SessionStoreUnavailableException)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = SessionStoreUnavailableMiddleware.RetryAfterSeconds.ToString();
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "temporarily_unavailable",
                    error_description = "The MCP session store is briefly unavailable. Retry shortly; your sign-in is still valid."
                });
                return;
            }

            if (sseViolation is not null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = sseViolation.Message,
                    code = sseViolation.Code
                });
                return;
            }

            if (context.Items["ApiKey"] is not string)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "unauthorized",
                    error_description = "Missing or invalid API key. Legacy SSE transport requires an explicit Authorization: Bearer or X-Api-Key header."
                });
                return;
            }

            await _next(context);
            return;
        }

        var validateApiKey = _configuration.GetValue<bool>("Authentication:ValidateApiKey", true);

        if (!validateApiKey)
        {
            _logger.LogWarning("API key validation is disabled");
            await _next(context);
            return;
        }

        var presented = ExtractApiKeyFromRequest(context);
        var apiKey = McpDelegatedOAuthClient.IsEnabled(_configuration)
            ? (AmbiguousCredential(context.Request) || string.IsNullOrEmpty(presented) || !IsValidKnowzKeyFormat(presented) ? null : presented)
            : ResolveOpaqueAccessToken(presented, sessionStore);

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("Request missing API key");
            context.Response.StatusCode = 401;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "invalid_token",
                error_description = "Missing or invalid access token. Include Authorization: Bearer <api-key> header."
            });
            return;
        }

        if (!IsValidKnowzKeyFormat(apiKey))
        {
            _logger.LogWarning("Invalid API key format");
            context.Response.StatusCode = 401;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "invalid_token",
                error_description = "Invalid API key format. Keys must start with kz_ or ukz_."
            });
            return;
        }

        context.Items["ApiKey"] = apiKey;
        await _next(context);
    }

    // --- Helper methods ---

    /// <summary>
    /// Extracts API key from request headers.
    /// Supports: X-Api-Key header, Authorization: Bearer header.
    /// </summary>
    internal static string? ExtractApiKeyFromRequest(HttpContext context)
    {
        var apiKey = context.Request.Headers["X-Api-Key"].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader) &&
                authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                apiKey = authHeader.Substring(7).Trim();
            }
        }

        return apiKey;
    }

    private sealed record SessionViolation(string Code, string Message);

    /// <summary>
    /// Extracts vault scoping parameters from validated query string values.
    /// </summary>
    private void ExtractVaultScoping(HttpContext context, string? validatedVaultId)
    {
        var defaultVaultId = context.Request.Query["defaultVaultId"].FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(validatedVaultId))
        {
            var trimmedVaultId = validatedVaultId.Trim();
            context.Items["SandboxVaultId"] = trimmedVaultId;
            _logger.LogInformation("MCP session sandboxed to vault: {VaultId}", trimmedVaultId);
        }

        if (!string.IsNullOrWhiteSpace(defaultVaultId))
        {
            var trimmedDefaultVaultId = defaultVaultId.Trim();
            context.Items["DefaultVaultId"] = trimmedDefaultVaultId;
            _logger.LogInformation("MCP session default vault: {VaultId}", trimmedDefaultVaultId);
        }
    }

    private static bool TryExtractSingleHeaderValue(
        IHeaderDictionary headers,
        string headerName,
        out bool present,
        out string? value,
        out bool conflicting)
    {
        present = headers.TryGetValue(headerName, out var rawValues);
        value = null;
        conflicting = false;
        if (!present)
            return true;

        if (rawValues.Count > 1)
        {
            conflicting = true;
            return false;
        }

        var single = rawValues.FirstOrDefault();
        value = string.IsNullOrWhiteSpace(single) ? null : single.Trim();
        return true;
    }

    private static bool TryExtractSingleQueryValue(
        IQueryCollection query,
        string key,
        out bool present,
        out string? value,
        out bool conflicting)
    {
        present = query.TryGetValue(key, out var rawValues);
        value = null;
        conflicting = false;
        if (!present)
            return true;

        // Reject ANY request with multiple query entries for this key (including empty/whitespace entries
        // such as ?vaultId=&vaultId=V1, ?vaultId=V1&vaultId=, or ?vaultId=V2&vaultId=V1).
        if (rawValues.Count > 1)
        {
            conflicting = true;
            return false;
        }

        var single = rawValues.FirstOrDefault();
        value = string.IsNullOrWhiteSpace(single) ? null : single.Trim();
        return true;
    }

    /// <summary>
    /// Opaque OAuth access tokens minted by /oauth/token live in a dedicated opaque-token
    /// keyspace separate from MCP transport sessions. Any Bearer/X-Api-Key credential that
    /// isn't a raw Knowz key is looked up ONLY in the opaque OAuth token store (never in
    /// MCP transport sessions); unknown or invalid values pass through unchanged so they
    /// fail the downstream format check and get a 401/403.
    /// </summary>
    private string? ResolveOpaqueAccessToken(string? credential, IMcpSessionStore sessionStore)
    {
        if (string.IsNullOrWhiteSpace(credential) || IsValidKnowzKeyFormat(credential))
            return credential;

        var entry = sessionStore.GetOpaqueAccessToken(credential);
        if (entry is not null)
        {
            if (entry.Kind != McpSessionEntryKind.OAuthOpaqueToken || !string.IsNullOrWhiteSpace(entry.SandboxVaultId))
            {
                _logger.LogWarning("Rejected opaque access token entry with invalid kind or sandbox binding");
                return credential;
            }

            if (!string.IsNullOrWhiteSpace(entry.ApiKey))
            {
                _logger.LogInformation("Resolved opaque OAuth access token to stored API key");
                return entry.ApiKey;
            }
        }
        else if (sessionStore is not RedisMcpSessionStore and not McpSessionStore)
        {
            var resolved = sessionStore.GetOpaqueAccessTokenApiKey(credential);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                _logger.LogInformation("Resolved opaque OAuth access token to stored API key");
                return resolved;
            }
        }

        return credential;
    }

    /// <summary>Log-safe description of a credential or session header: presence only.</summary>
    internal static string DescribePresence(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "(none)" : "present";

    /// <summary>Log-safe description of an Authorization header: the Bearer scheme name and presence only.</summary>
    internal static string DescribeAuthorizationPresence(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return "(none)";
        // Only a known scheme name is echoed; an unknown first token could itself be a raw credential.
        return header.TrimStart().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? "Bearer present" : "present";
    }

    private async Task<(string? Credential, string? Binding)> ResolveDelegatedCredentialAsync(
        HttpContext context, string? credential)
    {
        // A delegated bearer and a direct key cannot compete for request authority.
        if (string.IsNullOrEmpty(credential) || AmbiguousCredential(context.Request)) return (null, null);
        if (IsValidKnowzKeyFormat(credential)) return (credential, McpDelegatedOAuthClient.KeyBinding(credential));
        if (!McpDelegatedOAuthClient.HasTokenShape(credential, McpDelegatedOAuthClient.AccessPrefix)
            || context.Request.Headers.Authorization.Count != 1
            || !string.Equals(context.Request.Headers.Authorization[0], "Bearer " + credential, StringComparison.OrdinalIgnoreCase)
            || context.Request.Headers.ContainsKey("X-Api-Key"))
            return (null, null);

        var client = new McpDelegatedOAuthClient(_configuration, context.RequestServices.GetRequiredService<IHttpClientFactory>());
        var authority = await client.ValidateAsync(credential, context.RequestAborted);
        return authority is null ? (null, null) : (credential, McpDelegatedOAuthClient.FamilyBinding(authority.FamilyId));
    }

    private static bool AmbiguousCredential(HttpRequest request) =>
        request.Headers.Authorization.Count > 1 || request.Headers["X-Api-Key"].Count > 1
        || request.Headers.ContainsKey("Authorization") && request.Headers.ContainsKey("X-Api-Key");

    private static bool IsValidKnowzKeyFormat(string apiKey)
    {
        return (apiKey.StartsWith("kz_") || apiKey.StartsWith("ukz_") || apiKey.StartsWith("ksh_") || apiKey.StartsWith("sh-")) && apiKey.Length >= 20;
    }

    /// <summary>
    /// Proxy mode: extract API key and store in session store.
    /// </summary>
    private async Task<SessionViolation?> ExtractApiKeyForProxyAsync(HttpContext context, IMcpSessionStore sessionStore)
    {
        // Presence only: never log any part of a credential or session id (no prefix, suffix or hash).
        _logger.LogInformation("ExtractApiKey: Path={Path}, X-Api-Key={XApiKeyPresence}, Authorization={AuthorizationPresence}, Mcp-Session-Id={SessionIdPresence}",
            context.Request.Path,
            DescribePresence(context.Request.Headers["X-Api-Key"].FirstOrDefault()),
            DescribeAuthorizationPresence(context.Request.Headers["Authorization"].FirstOrDefault()),
            DescribePresence(context.Request.Headers["Mcp-Session-Id"].FirstOrDefault()));

        var isStreamableMcp = context.Request.Path.StartsWithSegments("/mcp");
        var delegatedMode = McpDelegatedOAuthClient.IsEnabled(_configuration);
        var presented = ExtractApiKeyFromRequest(context);
        string? explicitApiKey;
        string? bindingCredential;
        if (delegatedMode)
        {
            (explicitApiKey, bindingCredential) = await ResolveDelegatedCredentialAsync(context, presented);
            // A session id is metadata, never a bearer or a way to recover one.
            if (explicitApiKey is null) return null;
            context.Items[McpDelegatedOAuthClient.BindingItem] = bindingCredential;
        }
        else
        {
            explicitApiKey = ResolveOpaqueAccessToken(presented, sessionStore);
            bindingCredential = explicitApiKey;
        }
        var apiKey = explicitApiKey;
        string? sessionId = null;

        // MCP 2026-07-28 removed sessions: the client re-sends its credentials on every request, so a
        // stateless request never mints, binds or refreshes an app session (that would write a 30-day
        // key per request). An id the client still holds from a handshake is honoured read-only.
        var statelessProtocol = Config.McpProtocolSetup.IsStatelessProtocolRequest(context);

        // B4-R4-01: Streamable HTTP transport sessions (Mcp-Session-Id / mcp_session cookie) are
        // strictly scoped to /mcp and must NEVER authenticate or bind Legacy SSE (/sse, /message).
        if (isStreamableMcp)
        {
            sessionId = context.Request.Headers["Mcp-Session-Id"].FirstOrDefault();

            // Cookie fallback: some MCP clients (including Claude Code) don't send the
            // Mcp-Session-Id header on subsequent requests after the initial handshake.
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = context.Request.Cookies["mcp_session"];
                if (!string.IsNullOrWhiteSpace(sessionId))
                {
                    _logger.LogInformation("Using MCP session from cookie fallback");
                }
            }
        }

        if (!TryExtractSingleQueryValue(context.Request.Query, "vaultId", out var hasVaultIdQuery, out var queryVaultId, out var conflictingQueryVaultId))
        {
            return new SessionViolation("sandbox_vault_violation", "Conflicting vaultId query parameters.");
        }

        McpSessionEntry? existingSession = null;
        if (isStreamableMcp && !string.IsNullOrWhiteSpace(sessionId))
        {
            // Always resolve existing session metadata on /mcp (even when Bearer is also present or
            // stateless protocol header is sent) so a bound SandboxVaultId can never be dropped or bypassed
            // and Redis outages fail closed with 503.
            existingSession = McpSessionBinding.ReadSession(sessionStore, sessionId);
        }

        // B4-R4-01 defense-in-depth: ANY resolved session entry MUST enforce its immutable owner hash
        // and SandboxVaultId — never fall into an unbound branch that uses existingSession.ApiKey.
        if (existingSession != null)
        {
            // Enforce immutable credential owner binding on existing Streamable HTTP sessions.
            if (!string.IsNullOrWhiteSpace(explicitApiKey))
            {
                if ((!delegatedMode && !IsValidKnowzKeyFormat(explicitApiKey)) || bindingCredential is null
                    || !SseStreamOwner.Matches(existingSession.OwnerHash, SseStreamOwner.For(bindingCredential))
                    || !string.Equals(existingSession.ApiKey, bindingCredential, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected MCP session request: credential owner mismatch");
                    return new SessionViolation("sandbox_vault_violation", "Presented MCP session belongs to a different credential owner.");
                }
            }
            else
            {
                apiKey = existingSession.ApiKey;
                _logger.LogInformation("Retrieved API key from session store for the presented MCP session");
            }

            // Enforce immutable SandboxVaultId binding on existing Streamable HTTP sessions.
            TryExtractSingleHeaderValue(
                context.Request.Headers,
                Services.Proxy.McpApiProxyService.SandboxVaultIdHeaderName,
                out var hasSandboxHeader,
                out var headerSandboxVaultId,
                out var conflictingSandboxHeader);

            var boundSandbox = existingSession.SandboxVaultId;
            if (!string.IsNullOrWhiteSpace(boundSandbox))
            {
                if (conflictingQueryVaultId || conflictingSandboxHeader)
                {
                    return new SessionViolation("sandbox_vault_violation", "Conflicting vaultId for sandboxed MCP session.");
                }

                if (hasVaultIdQuery && string.IsNullOrWhiteSpace(queryVaultId))
                {
                    return new SessionViolation("sandbox_vault_violation", "Cannot remove vaultId from a sandboxed MCP session.");
                }

                if (!string.IsNullOrWhiteSpace(queryVaultId)
                    && !string.Equals(queryVaultId, boundSandbox, StringComparison.OrdinalIgnoreCase))
                {
                    return new SessionViolation("sandbox_vault_violation", "Conflicting vaultId for sandboxed MCP session.");
                }

                if (hasSandboxHeader
                    && (string.IsNullOrWhiteSpace(headerSandboxVaultId)
                        || !string.Equals(headerSandboxVaultId, boundSandbox, StringComparison.OrdinalIgnoreCase)))
                {
                    return new SessionViolation("sandbox_vault_violation", "Conflicting sandbox header for sandboxed MCP session.");
                }

                context.Items["SandboxVaultId"] = boundSandbox;
            }
            else
            {
                if (conflictingQueryVaultId || !string.IsNullOrWhiteSpace(queryVaultId))
                {
                    return new SessionViolation("sandbox_vault_violation", "Conflicting vaultId for existing MCP session.");
                }

                if (conflictingSandboxHeader || !string.IsNullOrWhiteSpace(headerSandboxVaultId))
                {
                    return new SessionViolation("sandbox_vault_violation", "Conflicting sandbox header for existing MCP session.");
                }
            }

            var defaultVaultId = context.Request.Query["defaultVaultId"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(defaultVaultId))
            {
                context.Items["DefaultVaultId"] = defaultVaultId.Trim();
            }
        }
        else
        {
            // No existing transport session bound (unbound /mcp handshake or Legacy SSE path).
            if (string.IsNullOrWhiteSpace(apiKey) && isStreamableMcp && !string.IsNullOrWhiteSpace(sessionId))
            {
                _logger.LogWarning("No API key found in session store for the presented MCP session");
            }

            // Vault scoping from validated query string only (ignores inbound sandbox header on unbound requests).
            ExtractVaultScoping(context, queryVaultId);
        }

        if (!string.IsNullOrWhiteSpace(apiKey) && (delegatedMode ? bindingCredential is not null : IsValidKnowzKeyFormat(apiKey)))
        {
            context.Items["ApiKey"] = apiKey;
            _logger.LogInformation("API key set in HttpContext.Items for path {Path}", context.Request.Path);

            if (isStreamableMcp && !statelessProtocol && !string.IsNullOrWhiteSpace(sessionId))
            {
                var effectiveSandbox = context.GetSandboxVaultId();
                // Never re-bind a session id that already belongs to a different key: issue a fresh id instead.
                var boundSessionId = McpSessionBinding.BindOrRotate(sessionStore, sessionId, bindingCredential ?? apiKey, effectiveSandbox)!;
                if (boundSessionId != sessionId)
                {
                    _logger.LogWarning("Presented MCP session is bound to a different API key; issued a fresh session");
                    sessionId = boundSessionId;
                }

                // Sliding cookie extension: refresh the session cookie on every authenticated request
                // so active clients never have their cookies expire mid-use
                context.Response.Cookies.Append("mcp_session", sessionId, new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.None,
                    MaxAge = OAuthService.SessionCookieMaxAge
                });

                _logger.LogInformation("Stored API key in session store for the MCP session");
            }
        }
        else if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning("API key found but invalid format");
        }
        else
        {
            _logger.LogWarning("No API key found in request for path {Path}", context.Request.Path);
        }

        if (isStreamableMcp && !statelessProtocol && !string.IsNullOrWhiteSpace(sessionId))
        {
            context.Items["McpSessionId"] = sessionId;
        }

        // The SDK runs stateless (Config/McpTransportSetup.cs) and answers 400 "Mcp-Session-Id header is not
        // supported in stateless mode" to any request that carries one. The app session id is already in
        // Items (handshake clients) and auth is resolved, so the header must never reach the SDK — not only
        // after a deploy: a second request on a session whose first request is still running on this copy
        // used to keep the header and fail (spec MCP_Protocol_2026_07_28 R3). An unauthenticated request is
        // answered 401 before the SDK and keeps the header so the 401 diagnostic can still name the session.
        if (context.Items["ApiKey"] is string && isStreamableMcp)
        {
            context.Request.Headers.Remove("Mcp-Session-Id");
        }

        return null;
    }
}

public static class McpAuthExtensions
{
    public static string? GetApiKey(this HttpContext context)
        => context.Items["ApiKey"] as string;

    public static Guid? GetTenantId(this HttpContext context)
        => context.Items["TenantId"] as Guid?;

    public static string? GetSandboxVaultId(this HttpContext context)
        => context.Items["SandboxVaultId"] as string;

    public static string? GetDefaultVaultId(this HttpContext context)
        => context.Items["DefaultVaultId"] as string;

    public static string? ResolveVaultId(this HttpContext context, string? toolVaultId)
    {
        var sandboxVaultId = context.GetSandboxVaultId();
        if (!string.IsNullOrWhiteSpace(sandboxVaultId))
            return sandboxVaultId;
        if (!string.IsNullOrWhiteSpace(toolVaultId))
            return toolVaultId;
        return context.GetDefaultVaultId();
    }

    public static bool IsSandboxed(this HttpContext context)
        => !string.IsNullOrWhiteSpace(context.GetSandboxVaultId());
}
