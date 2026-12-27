using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Knowz.MCP.Helpers;
using Knowz.MCP.Middleware;
using Knowz.MCP.Services;
using Knowz.MCP.Services.Session;

namespace Knowz.MCP.Endpoints;

public static class OAuthEndpoints
{
    public static WebApplication MapOAuthEndpoints(this WebApplication app)
    {
        // RFC 8414: OAuth 2.0 Authorization Server Metadata
        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext context) =>
        {
            var baseUrl = ApiKeyValidator.GetBaseUrl(context);
            return Results.Json(new
            {
                issuer = baseUrl,
                authorization_endpoint = $"{baseUrl}/oauth/authorize",
                token_endpoint = $"{baseUrl}/oauth/token",
                revocation_endpoint = McpDelegatedOAuthClient.IsEnabled(context.RequestServices.GetRequiredService<IConfiguration>())
                    ? $"{baseUrl}/oauth/revoke" : null,
                registration_endpoint = $"{baseUrl}/oauth/register",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code", "client_credentials", "refresh_token" },
                code_challenge_methods_supported = new[] { "S256" },
                // RFC 9207 (adopted by MCP 2026-07-28): every authorization response carries iss.
                authorization_response_iss_parameter_supported = true,
                token_endpoint_auth_methods_supported = new[] { "client_secret_post", "client_secret_basic", "none" },
                // openid/email are identity scopes served by /oauth/userinfo. The protected-resource
                // metadata below deliberately stays mcp:* only — those are the RESOURCE's scopes.
                scopes_supported = new[] { "openid", "email", "mcp:read", "mcp:write" }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        });

        // RFC 9728: OAuth 2.0 Protected Resource Metadata.
        // The advertised resource identifier has a path component ("{baseUrl}/mcp"), so RFC 9728
        // requires a compliant client to insert the well-known segment BEFORE that path:
        //   {baseUrl}/.well-known/oauth-protected-resource/mcp
        // Both forms are served directly and identically (never a redirect): the path-inserted
        // form for compliant clients, the root form as a compatibility alias for clients that
        // discovered via the historical WWW-Authenticate value or probe the bare well-known path.
        // Single builder so the two documents cannot drift.
        var buildProtectedResourceMetadata = (string baseUrl) => new
        {
            resource = $"{baseUrl}/mcp",
            authorization_servers = new[] { baseUrl },
            scopes_supported = new[] { "mcp:read", "mcp:write" },
            bearer_methods_supported = new[] { "header" },
            resource_documentation = $"{baseUrl}/docs"
        };

        app.MapGet("/.well-known/oauth-protected-resource", (HttpContext context) =>
            Results.Json(buildProtectedResourceMetadata(ApiKeyValidator.GetBaseUrl(context))));

        app.MapGet("/.well-known/oauth-protected-resource/mcp", (HttpContext context) =>
            Results.Json(buildProtectedResourceMetadata(ApiKeyValidator.GetBaseUrl(context))));

        // OpenID Connect Discovery. Clients that gate features on OIDC (e.g. OpenAI Apps
        // enterprise domain restrictions) need userinfo_endpoint, the openid + email scopes and
        // a verified-email claim advertised here. No jwks_uri / id_token_signing_alg_values:
        // access tokens are opaque and no ID token is issued, so there is no key set to
        // publish — identity is served exclusively by the userinfo endpoint.
        app.MapGet("/.well-known/openid-configuration", (HttpContext context) =>
        {
            var baseUrl = ApiKeyValidator.GetBaseUrl(context);
            return Results.Json(new
            {
                issuer = baseUrl,
                authorization_endpoint = $"{baseUrl}/oauth/authorize",
                token_endpoint = $"{baseUrl}/oauth/token",
                revocation_endpoint = McpDelegatedOAuthClient.IsEnabled(context.RequestServices.GetRequiredService<IConfiguration>())
                    ? $"{baseUrl}/oauth/revoke" : null,
                userinfo_endpoint = $"{baseUrl}/oauth/userinfo",
                registration_endpoint = $"{baseUrl}/oauth/register",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code", "client_credentials", "refresh_token" },
                subject_types_supported = new[] { "public" },
                scopes_supported = new[] { "openid", "email", "mcp:read", "mcp:write" },
                claims_supported = new[] { "sub", "email", "email_verified" },
                code_challenge_methods_supported = new[] { "S256" },
                authorization_response_iss_parameter_supported = true,
                token_endpoint_auth_methods_supported = new[] { "client_secret_post", "client_secret_basic", "none" }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        });

        // OpenID Connect UserInfo. Lives under /oauth so McpAuthMiddleware passes it through;
        // the endpoint enforces the Bearer credential itself. Accepts an opaque access token
        // minted by /oauth/token, or a raw API key (validated against the backend every call).
        app.MapMethods("/oauth/userinfo", new[] { "GET", "POST" }, async (
            HttpContext context,
            IOAuthService oauthService,
            IHttpClientFactory httpClientFactory) =>
        {
            var sessionStore = context.RequestServices.GetRequiredService<IMcpSessionStore>();
            IResult InvalidToken(string description)
            {
                context.Response.Headers["WWW-Authenticate"] = "Bearer error=\"invalid_token\"";
                return Results.Json(new { error = "invalid_token", error_description = description }, statusCode: 401);
            }

            var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
            var token = !string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? authHeader.Substring(7).Trim()
                : null;

            if (string.IsNullOrEmpty(token) || context.Request.Headers.Authorization.Count != 1)
                return InvalidToken("Missing or ambiguous access token. Include Authorization: Bearer <access_token>.");

            var v2Configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            if (McpDelegatedOAuthClient.IsEnabled(v2Configuration) && !ApiKeyValidator.IsValidApiKey(token))
            {
                var delegated = new McpDelegatedOAuthClient(v2Configuration, httpClientFactory);
                var authority = await delegated.ValidateAsync(token, context.RequestAborted);
                if (authority is null) return InvalidToken("Access token is invalid, expired or revoked.");
                if (authority.IsTenantCredential || authority.UserId is null || string.IsNullOrWhiteSpace(authority.Email))
                    return Results.Json(new { error = "access_denied" }, statusCode: 403);
                var scopes = authority.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!scopes.Contains("openid", StringComparer.Ordinal) || !scopes.Contains("email", StringComparer.Ordinal))
                {
                    context.Response.Headers["WWW-Authenticate"] = "Bearer error=\"insufficient_scope\", scope=\"openid email\"";
                    return Results.Json(new { error = "insufficient_scope" }, statusCode: 403);
                }
                return Results.Json(new { sub = authority.UserId, email = authority.Email, email_verified = true });
            }

            var isRawApiKey = ApiKeyValidator.IsValidApiKey(token);
            string? apiKey;
            if (isRawApiKey)
            {
                apiKey = token;
            }
            else
            {
                var opaqueEntry = sessionStore.GetOpaqueAccessToken(token);
                if (opaqueEntry is not null)
                {
                    apiKey = opaqueEntry.Kind == McpSessionEntryKind.OAuthOpaqueToken
                             && string.IsNullOrWhiteSpace(opaqueEntry.SandboxVaultId)
                        ? opaqueEntry.ApiKey
                        : null;
                }
                else
                {
                    apiKey = sessionStore is RedisMcpSessionStore or McpSessionStore
                        ? null
                        : sessionStore.GetOpaqueAccessTokenApiKey(token);
                }
            }

            if (string.IsNullOrWhiteSpace(apiKey))
                return InvalidToken("Access token is invalid, expired or revoked.");

            var claims = isRawApiKey ? null : oauthService.TryGetUserInfo(token);

            // Older claims may contain a workspace contact. Re-establish person authority
            // before returning userinfo, including for raw keys and older opaque tokens.
            if (claims?.IdentityEvidenceChecked != true)
            {
                ApiKeyOwner owner;
                try
                {
                    var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
                    owner = await ValidateApiKeyAsync(httpClientFactory.CreateClient("McpApiClient"), configuration, apiKey);
                }
                catch (Exception)
                {
                    return Results.Json(new
                    {
                        error = "temporarily_unavailable",
                        error_description = "Unable to reach the authentication service. Please try again."
                    }, statusCode: 503);
                }

                if (!owner.IsValid)
                    return InvalidToken("The credential behind this access token is no longer valid.");

                claims = BuildClaims(apiKey, owner.UserId, owner.Email, owner.EmailVerified);
                if (!isRawApiKey)
                    oauthService.StoreUserInfo(token, claims);
            }

            // Never answer 200 without a verified email — callers use this claim for
            // domain-based access decisions, so a partial document is worse than a refusal.
            if (string.IsNullOrEmpty(claims.Email) || !claims.EmailVerified)
            {
                return Results.Json(new
                {
                    error = "access_denied",
                    error_description = "No verified email address is available for this account."
                }, statusCode: 403);
            }

            return Results.Json(new
            {
                sub = claims.Sub,
                email = claims.Email,
                email_verified = claims.EmailVerified
            });
        });

        // OAuth2 Token Endpoint
        app.MapPost("/oauth/token", async (HttpContext context, IOAuthService oauthService) =>
        {
            var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            var delegated = McpDelegatedOAuthClient.IsEnabled(configuration)
                ? new McpDelegatedOAuthClient(configuration, context.RequestServices.GetRequiredService<IHttpClientFactory>())
                : null;

            var contentType = context.Request.ContentType ?? "";

            if (!contentType.Contains("application/x-www-form-urlencoded"))
            {
                return Results.BadRequest(new
                {
                    error = "invalid_request",
                    error_description = "Content-Type must be application/x-www-form-urlencoded"
                });
            }

            var form = await context.Request.ReadFormAsync();
            var grantType = form["grant_type"].FirstOrDefault();
            if (delegated is not null && !ValidResource(context, form["resource"]))
                return Results.BadRequest(new { error = "invalid_target" });


            if (grantType == "authorization_code")
            {
                var code = form["code"].FirstOrDefault();
                var redirectUri = form["redirect_uri"].FirstOrDefault();
                var codeVerifier = form["code_verifier"].FirstOrDefault();

                if (string.IsNullOrEmpty(code))
                    return Results.BadRequest(new { error = "invalid_request", error_description = "Missing code" });

                if (string.IsNullOrEmpty(redirectUri))
                    return Results.BadRequest(new { error = "invalid_request", error_description = "Missing redirect_uri" });

                if (string.IsNullOrEmpty(codeVerifier))
                    return Results.BadRequest(new { error = "invalid_request", error_description = "Missing code_verifier for PKCE" });

                var clientId = ReadTokenClientId(context, form["client_id"].FirstOrDefault());
                var tokenResult = delegated is null
                    ? oauthService.ExchangeCode(code, codeVerifier, redirectUri)
                    : string.IsNullOrWhiteSpace(clientId) || !McpDelegatedOAuthClient.HasTokenShape(code, McpDelegatedOAuthClient.CodePrefix)
                        ? null : await delegated.ExchangeCodeAsync(code, clientId, redirectUri, codeVerifier, context.RequestAborted);
                if (tokenResult == null)
                    return Results.BadRequest(new { error = "invalid_grant", error_description = "Invalid or expired authorization code" });

                if (delegated is not null) return DelegatedTokenResult(tokenResult);
                return Results.Json(new
                {
                    access_token = tokenResult.AccessToken,
                    token_type = tokenResult.TokenType,
                    expires_in = tokenResult.ExpiresIn,
                    scope = tokenResult.Scope,
                    refresh_token = tokenResult.RefreshToken
                });
            }

            if (grantType == "client_credentials")
            {
                string? clientId = form["client_id"].FirstOrDefault();
                string? clientSecret = form["client_secret"].FirstOrDefault();

                var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(authHeader))
                {
                    if (authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var encodedCredentials = authHeader.Substring(6).Trim();
                            var decodedBytes = Convert.FromBase64String(encodedCredentials);
                            var decodedCredentials = Encoding.UTF8.GetString(decodedBytes);
                            var parts = decodedCredentials.Split(':', 2);

                            if (parts.Length == 2)
                            {
                                clientId = parts[0];
                                clientSecret = parts[1];
                            }
                        }
                        catch (FormatException)
                        {
                            return Results.BadRequest(new
                            {
                                error = "invalid_request",
                                error_description = "Invalid Basic authentication format"
                            });
                        }
                    }
                    else if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        clientSecret = authHeader.Substring(7).Trim();
                        clientId = clientId ?? "public-client";
                    }
                }

                if (string.IsNullOrWhiteSpace(clientSecret))
                {
                    return Results.BadRequest(new
                    {
                        error = "invalid_request",
                        error_description = "Missing client_secret"
                    });
                }

                if (!ApiKeyValidator.IsValidApiKey(clientSecret))
                {
                    return Results.Unauthorized();
                }

                if (delegated is not null)
                {
                    if (string.IsNullOrWhiteSpace(clientId))
                        return Results.BadRequest(new { error = "invalid_request", error_description = "Missing client_id" });
                    var tokens = await delegated.ExplicitKeyTokensAsync(clientSecret, clientId, form["scope"].FirstOrDefault(), context.RequestAborted);
                    return tokens is null ? Results.Unauthorized() : DelegatedTokenResult(tokens);
                }

                // Issue an opaque session-store-backed token instead of returning the raw
                // API key. McpAuthMiddleware maps it back on subsequent requests.
                var opaqueToken = oauthService.IssueOpaqueAccessToken(clientSecret);

                var refreshToken = oauthService.CreateRefreshToken(clientSecret, "mcp:read mcp:write");

                return Results.Json(new
                {
                    access_token = opaqueToken,
                    token_type = "Bearer",
                    expires_in = oauthService.AccessTokenExpirySeconds,
                    scope = "mcp:read mcp:write",
                    refresh_token = refreshToken
                });
            }

            if (grantType == "refresh_token")
            {
                var refreshToken = form["refresh_token"].FirstOrDefault();

                if (string.IsNullOrEmpty(refreshToken))
                    return Results.BadRequest(new { error = "invalid_request", error_description = "Missing refresh_token" });

                var clientId = ReadTokenClientId(context, form["client_id"].FirstOrDefault());
                var tokenResult = delegated is null ? oauthService.ExchangeRefreshToken(refreshToken)
                    : string.IsNullOrWhiteSpace(clientId) || !McpDelegatedOAuthClient.HasTokenShape(refreshToken, McpDelegatedOAuthClient.RefreshPrefix)
                        ? null : await delegated.RefreshAsync(refreshToken, clientId, context.RequestAborted);
                if (tokenResult == null)
                    return Results.BadRequest(new { error = "invalid_grant", error_description = "Invalid or expired refresh token" });

                if (delegated is not null) return DelegatedTokenResult(tokenResult);
                return Results.Json(new
                {
                    access_token = tokenResult.AccessToken,
                    token_type = tokenResult.TokenType,
                    expires_in = tokenResult.ExpiresIn,
                    scope = tokenResult.Scope,
                    refresh_token = tokenResult.RefreshToken
                });
            }

            return Results.BadRequest(new
            {
                error = "unsupported_grant_type",
                error_description = "Supported grant types: authorization_code, client_credentials, refresh_token"
            });
        });

        app.MapPost("/oauth/revoke", async (HttpContext context, IHttpClientFactory clients) =>
        {
            if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "invalid_request" });
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var token = form["token"].FirstOrDefault();
            var clientId = ReadTokenClientId(context, form["client_id"].FirstOrDefault());
            var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            if (McpDelegatedOAuthClient.IsEnabled(configuration))
            {
                if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(clientId))
                    return Results.BadRequest(new { error = "invalid_request" });
                if (McpDelegatedOAuthClient.HasTokenShape(token, McpDelegatedOAuthClient.AccessPrefix)
                    || McpDelegatedOAuthClient.HasTokenShape(token, McpDelegatedOAuthClient.RefreshPrefix))
                    await new McpDelegatedOAuthClient(configuration, clients).RevokeAsync(token, clientId, context.RequestAborted);
                return Results.Ok();
            }
            return Results.NotFound();
        });

        // OAuth2 Authorization Endpoint - Browser-based flow
        app.MapGet("/oauth/authorize", async (HttpContext context, IOAuthService oauthService, IMcpSSOService mcpSSOService) =>
        {
            if (McpDelegatedOAuthClient.IsEnabled(context.RequestServices.GetRequiredService<IConfiguration>())
                && !ValidResource(context, context.Request.Query["resource"]))
                return Results.BadRequest(new { error = "invalid_target" });

            var responseType = context.Request.Query["response_type"].FirstOrDefault();
            var clientId = context.Request.Query["client_id"].FirstOrDefault();
            var redirectUri = context.Request.Query["redirect_uri"].FirstOrDefault();
            var scope = context.Request.Query["scope"].FirstOrDefault() ?? "mcp:read mcp:write";
            var state = context.Request.Query["state"].FirstOrDefault() ?? "";
            var codeChallenge = context.Request.Query["code_challenge"].FirstOrDefault();
            var codeChallengeMethod = context.Request.Query["code_challenge_method"].FirstOrDefault() ?? "S256";

            if (responseType != "code")
                return Results.BadRequest(new { error = "unsupported_response_type", error_description = "Only 'code' response type is supported" });

            if (string.IsNullOrEmpty(clientId))
                return Results.BadRequest(new { error = "invalid_request", error_description = "Missing client_id" });

            if (string.IsNullOrEmpty(redirectUri))
                return Results.BadRequest(new { error = "invalid_request", error_description = "Missing redirect_uri" });

            var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            var hostedCallbackPolicy = context.RequestServices.GetRequiredService<HostedConnectorCallbackPolicy>();

            if (!IsAllowedRedirectUri(redirectUri, hostedCallbackPolicy))
                return Results.BadRequest(new { error = "invalid_request", error_description = "redirect_uri must be localhost, a valid native app scheme, or a registered hosted connector callback" });

            if (string.IsNullOrEmpty(codeChallenge))
                return Results.BadRequest(new { error = "invalid_request", error_description = "PKCE code_challenge is required" });

            McpIngressMiddleware.AllowValidatedFormRedirect(context, redirectUri);
            var authRequest = oauthService.CreateAuthorizationRequest(
                clientId, redirectUri, scope, state, codeChallenge, codeChallengeMethod);

            var baseUrl = ApiKeyValidator.GetBaseUrl(context);
            var authPageOptions = await ResolveAuthPageOptionsAsync(mcpSSOService);
            var apiKeyHelpUrl = configuration["MCP:ApiKeyHelpUrl"];
            var backendMode = configuration["MCP:BackendMode"] ?? "proxy";
            var html = OAuthPageGenerator.GenerateLoginPage(authRequest.RequestId, baseUrl, scope,
                ssoProviders: authPageOptions.SsoProviders,
                apiKeyHelpUrl: apiKeyHelpUrl,
                backendMode: backendMode,
                authPageOptions: authPageOptions);

            return Results.Content(html, "text/html");
        });

        // Handle login form submission (API key or username/password)
        app.MapPost("/oauth/authorize", async (HttpContext context, IOAuthService oauthService, IMcpSSOService mcpSSOService, IHttpClientFactory httpClientFactory) =>
        {
            var form = await context.Request.ReadFormAsync();
            var requestId = form["request_id"].FirstOrDefault();
            var apiKey = form["api_key"].FirstOrDefault();
            var email = form["email"].FirstOrDefault();
            var password = form["password"].FirstOrDefault();

            if (string.IsNullOrEmpty(requestId))
                return Results.BadRequest(new { error = "invalid_request", error_description = "Missing request_id" });

            var authRequest = oauthService.GetAuthorizationRequest(requestId);
            if (authRequest == null)
                return Results.BadRequest(new { error = "invalid_request", error_description = "Authorization request expired or not found" });

            McpIngressMiddleware.AllowValidatedFormRedirect(context, authRequest.RedirectUri);
            var authPageOptions = await ResolveAuthPageOptionsAsync(mcpSSOService);
            var ssoProviders = authPageOptions.SsoProviders;
            var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            var apiKeyHelpUrl = configuration["MCP:ApiKeyHelpUrl"];
            var backendMode = configuration["MCP:BackendMode"] ?? "proxy";
            var apiBaseUrl = configuration["Knowz:BaseUrl"]
                ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured");
            var client = httpClientFactory.CreateClient("McpApiClient");
            OidcUserClaims? userClaims = null;

            // Helper to render login page with error
            IResult RenderError(string error)
            {
                var baseUrl = ApiKeyValidator.GetBaseUrl(context);
                var errorHtml = OAuthPageGenerator.GenerateLoginPage(requestId, baseUrl, authRequest.Scope,
                    error,
                    ssoProviders: ssoProviders,
                    apiKeyHelpUrl: apiKeyHelpUrl,
                    backendMode: backendMode,
                    authPageOptions: authPageOptions);
                return Results.Content(errorHtml, "text/html");
            }

            if (McpDelegatedOAuthClient.IsEnabled(configuration))
            {
                var delegated = new McpDelegatedOAuthClient(configuration, httpClientFactory);
                McpDelegatedOAuthClient.CodeWire? delegatedCode;
                try
                {
                    if (!string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(password) && authPageOptions.ShowPasswordLogin)
                        delegatedCode = await delegated.PasswordCodeAsync(authRequest, email, password, context.RequestAborted);
                    else if (!string.IsNullOrEmpty(apiKey) && authPageOptions.ShowApiKeyLogin && ApiKeyValidator.IsValidApiKey(apiKey))
                        delegatedCode = await delegated.ExplicitKeyCodeAsync(authRequest, apiKey, context.RequestAborted);
                    else return RenderError("Sign in with an enabled authentication method.");
                }
                catch (HttpRequestException)
                {
                    return RenderError("Unable to connect to the authentication service. Please try again.");
                }
                if (delegatedCode is null) return RenderError("Unable to authorize this credential. Please check your sign-in and try again.");
                var delegatedRedirect = OAuthAuthorizationResponse.BuildRedirect(authRequest.RedirectUri, delegatedCode.Code,
                    authRequest.State, ApiKeyValidator.GetBaseUrl(context));
                return Results.Redirect(delegatedRedirect);
            }

            // Username/password authentication (all modes — platform and self-hosted)
            if (!string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(password))
            {
                if (!authPageOptions.ShowPasswordLogin)
                    return RenderError("Organization SSO is required for username/password sign-in. Use SSO or an API key.");

                var serviceKey = configuration["MCP:ServiceKey"];
                if (string.IsNullOrEmpty(serviceKey))
                    return RenderError("Server configuration error. MCP:ServiceKey is not configured.");

                try
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, $"{apiBaseUrl}/api/v1/internal/mcp/authenticate")
                    {
                        Content = JsonContent.Create(new { email, password })
                    };
                    request.Headers.Add("X-Service-Key", serviceKey);

                    var response = await client.SendAsync(request);
                    if (!response.IsSuccessStatusCode)
                        return RenderError("Invalid username or password.");

                    var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                    if (body.TryGetProperty("data", out var data) &&
                        data.TryGetProperty("apiKey", out var apiKeyEl))
                    {
                        apiKey = apiKeyEl.GetString();
                    }

                    if (string.IsNullOrEmpty(apiKey))
                        return RenderError("Authentication succeeded but no API key was returned.");

                    var owner = ReadAccountOwner(GetProperty(body, "data"));
                    userClaims = BuildClaims(apiKey, owner.UserId, owner.Email, owner.EmailVerified);
                }
                catch (Exception)
                {
                    return RenderError("Unable to connect to the authentication service. Please try again.");
                }
            }
            // API key authentication
            else if (!string.IsNullOrEmpty(apiKey))
            {
                if (!ApiKeyValidator.IsValidApiKey(apiKey))
                    return RenderError("Invalid API key format. Keys must start with kz_, ukz_, or ksh_ and be at least 20 characters.");

                // Validate API key by calling the backend API
                try
                {
                    var owner = await ValidateApiKeyAsync(client, configuration, apiKey);
                    if (!owner.IsValid)
                        return RenderError("Invalid or expired API key. Please check your key and try again.");

                    userClaims = BuildClaims(apiKey, owner.UserId, owner.Email, owner.EmailVerified);
                }
                catch (Exception)
                {
                    return RenderError("Unable to validate API key. Please try again.");
                }
            }
            else
            {
                return RenderError("Please enter your credentials or API key.");
            }

            // CompleteAuthorization removes the request from Redis/in-memory atomically.
            // A double-submit or stale browser tab can race past the GetAuthorizationRequest
            // check above and surface as InvalidOperationException here — render the
            // friendly error page rather than a 500, matching the SSO-callback handler below.
            string code;
            try
            {
                code = oauthService.CompleteAuthorization(requestId, apiKey!, userClaims);
            }
            catch (InvalidOperationException)
            {
                var baseUrl = ApiKeyValidator.GetBaseUrl(context);
                var errorHtml = OAuthPageGenerator.GenerateErrorPage(baseUrl, "Authorization request expired. Please try again.");
                return Results.Content(errorHtml, "text/html");
            }

            var redirectUrl = OAuthAuthorizationResponse.BuildRedirect(
                authRequest.RedirectUri, code, authRequest.State, ApiKeyValidator.GetBaseUrl(context));

            return Results.Redirect(redirectUrl);
        });

        // RFC 7591: OAuth 2.0 Dynamic Client Registration
        app.MapPost("/oauth/register", async (HttpContext context) =>
        {
            try
            {
                var registration = await context.Request.ReadFromJsonAsync<JsonElement>();

                var clientName = registration.TryGetProperty("client_name", out var nameEl)
                    ? nameEl.GetString() ?? "unknown-client"
                    : "unknown-client";

                var redirectUris = registration.TryGetProperty("redirect_uris", out var urisEl)
                    ? urisEl.EnumerateArray().Select(u => u.GetString()).ToArray()
                    : Array.Empty<string?>();

                var clientId = $"mcp-{Guid.NewGuid():N}".Substring(0, 32);
                var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                return Results.Json(new
                {
                    client_id = clientId,
                    client_name = clientName,
                    redirect_uris = redirectUris,
                    grant_types = new[] { "authorization_code", "refresh_token" },
                    response_types = new[] { "code" },
                    token_endpoint_auth_method = "none",
                    client_id_issued_at = issuedAt,
                    client_secret_expires_at = 0
                });
            }
            catch (JsonException)
            {
                return Results.BadRequest(new
                {
                    error = "invalid_client_metadata",
                    error_description = "Invalid JSON in registration request"
                });
            }
        });

        // SSO initiation - redirects to OIDC provider
        app.MapGet("/oauth/sso/start", async (HttpContext context, IOAuthService oauthService, IMcpSSOService mcpSSOService) =>
        {
            var provider = context.Request.Query["provider"].FirstOrDefault();
            var requestId = context.Request.Query["requestId"].FirstOrDefault();

            if (string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(requestId))
                return Results.BadRequest(new { error = "Missing provider or requestId" });

            // Verify the MCP OAuth request exists
            var authRequest = oauthService.GetAuthorizationRequest(requestId);
            if (authRequest == null)
                return Results.BadRequest(new { error = "Authorization request not found or expired" });

            var baseUrl = ApiKeyValidator.GetBaseUrl(context);
            // Identity providers match redirect_uri exactly. The server answers on several host aliases
            // (mcp.knowz.io, mcp.knowz.cloud, ...), so a per-host callback breaks sign-in on every alias that
            // is not registered with Google/Entra (#1566). When MCP:SsoCallbackBaseUrl is set, every flow
            // uses that one registered callback; the originating host stays the RFC 9207 issuer.
            var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            var callbackUrl = BuildSsoCallbackUrl(configuration["MCP:SsoCallbackBaseUrl"], baseUrl);

            var result = await mcpSSOService.StartSSOFlowAsync(provider, requestId, callbackUrl, baseUrl);
            if (!result.Success)
                return Results.BadRequest(new { error = result.ErrorMessage });

            return Results.Redirect(result.AuthorizationUrl!);
        });

        // SSO callback - receives OIDC callback, resolves to API key, completes MCP OAuth flow
        app.MapGet("/oauth/sso/callback", async (HttpContext context, IOAuthService oauthService, IMcpSSOService mcpSSOService) =>
        {
            var code = context.Request.Query["code"].FirstOrDefault();
            var state = context.Request.Query["state"].FirstOrDefault();
            var error = context.Request.Query["error"].FirstOrDefault();

            var baseUrl = ApiKeyValidator.GetBaseUrl(context);

            // Handle OIDC error responses (user cancelled, etc.)
            if (!string.IsNullOrEmpty(error))
            {
                var errorDescription = context.Request.Query["error_description"].FirstOrDefault()
                    ?? "Authentication was cancelled.";
                var errorHtml = OAuthPageGenerator.GenerateErrorPage(baseUrl, errorDescription);
                return Results.Content(errorHtml, "text/html");
            }

            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state))
            {
                var errorHtml = OAuthPageGenerator.GenerateErrorPage(baseUrl, "Missing authorization code or state parameter.");
                return Results.Content(errorHtml, "text/html");
            }

            var result = await mcpSSOService.HandleSSOCallbackAsync(code, state);
            if (!result.Success)
            {
                var errorHtml = OAuthPageGenerator.GenerateErrorPage(baseUrl, result.ErrorMessage ?? "SSO authentication failed.");
                return Results.Content(errorHtml, "text/html");
            }

            // Get the MCP OAuth request BEFORE completing (CompleteAuthorization removes it)
            var authRequest = oauthService.GetAuthorizationRequest(result.RequestId!);
            if (authRequest == null)
            {
                var errorHtml = OAuthPageGenerator.GenerateErrorPage(baseUrl, "Authorization request expired. Please try again.");
                return Results.Content(errorHtml, "text/html");
            }

            // Complete the MCP OAuth authorization request with the resolved API key
            string authCode;
            try
            {
                var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
                if (McpDelegatedOAuthClient.IsEnabled(configuration))
                {
                    if (!McpDelegatedOAuthClient.HasTokenShape(result.DelegatedCode, McpDelegatedOAuthClient.CodePrefix))
                        throw new InvalidOperationException("The delegated authorization is unavailable.");
                    authCode = result.DelegatedCode!;
                }
                else
                {
                    authCode = oauthService.CompleteAuthorization(result.RequestId!, result.ApiKey!,
                        BuildClaims(result.ApiKey!, result.UserId, result.Email, result.EmailVerified));
                }
            }
            catch (InvalidOperationException)
            {
                var errorHtml = OAuthPageGenerator.GenerateErrorPage(baseUrl, "Authorization request expired. Please try again.");
                return Results.Content(errorHtml, "text/html");
            }

            // The issuer is the host the client discovered (where the flow started), which may differ from
            // the canonical callback host this request arrived on.
            var issuer = string.IsNullOrEmpty(result.IssuerBaseUrl) ? baseUrl : result.IssuerBaseUrl;
            var redirectUrl = OAuthAuthorizationResponse.BuildRedirect(authRequest.RedirectUri, authCode, authRequest.State, issuer);
            return Results.Redirect(redirectUrl);
        });

        return app;
    }

    /// <summary>
    /// The redirect_uri sent to the identity provider. A configured absolute https (or http for local dev)
    /// MCP:SsoCallbackBaseUrl wins so every host alias uses one registered callback; otherwise the
    /// request's own base URL (previous behaviour, used by portable/self-hosted installs).
    /// </summary>
    internal static string BuildSsoCallbackUrl(string? configuredBaseUrl, string requestBaseUrl)
    {
        var baseUrl = requestBaseUrl;
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl) &&
            Uri.TryCreate(configuredBaseUrl.Trim(), UriKind.Absolute, out var configured) &&
            (configured.Scheme == Uri.UriSchemeHttps || configured.Scheme == Uri.UriSchemeHttp) &&
            string.IsNullOrEmpty(configured.Query) && string.IsNullOrEmpty(configured.Fragment))
        {
            baseUrl = configured.GetLeftPart(UriPartial.Path);
        }

        return $"{baseUrl.TrimEnd('/')}/oauth/sso/callback";
    }

    /// <summary>Who a validated API key belongs to, as far as the backend told us.</summary>
    private static IResult DelegatedTokenResult(TokenResult tokens) => Results.Json(new
    {
        access_token = tokens.AccessToken,
        token_type = tokens.TokenType,
        expires_in = tokens.ExpiresIn,
        scope = tokens.Scope,
        refresh_token = tokens.RefreshToken,
        refresh_token_expires_in = tokens.RefreshExpiresIn
    });

    private static bool ValidResource(HttpContext context, Microsoft.Extensions.Primitives.StringValues resource) =>
        resource.Count == 0 || resource.Count == 1 &&
            string.Equals(resource[0], ApiKeyValidator.GetBaseUrl(context).TrimEnd('/') + "/mcp", StringComparison.Ordinal);

    private static string? ReadTokenClientId(HttpContext context, string? formClient)
    {
        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count > 1) return null;
        var header = authorization.FirstOrDefault();
        if (header is null || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return formClient;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            var delimiter = decoded.IndexOf(':');
            if (delimiter <= 0) return null;
            var basicClient = decoded[..delimiter];
            return string.IsNullOrEmpty(formClient) || formClient == basicClient ? basicClient : null;
        }
        catch (FormatException) { return null; }
    }

    private sealed record ApiKeyOwner(bool IsValid, string? UserId = null, string? Email = null, bool EmailVerified = false);

    /// <summary>
    /// Validates an API key against the backend and reads back its owner.
    /// Platform mode: POST /api/v1/auth/validate-key (checks all key sources incl. TenantApiKeys).
    /// Self-hosted or custom endpoint: GET with X-Api-Key header.
    /// Transport failures propagate so callers can tell "invalid" from "unreachable".
    /// </summary>
    private static async Task<ApiKeyOwner> ValidateApiKeyAsync(HttpClient client, IConfiguration configuration, string apiKey)
    {
        var apiBaseUrl = configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured");
        var backendMode = configuration["MCP:BackendMode"] ?? "proxy";
        var validationEndpoint = configuration["MCP:ApiKeyValidationEndpoint"]
            ?? (backendMode.Equals("selfhosted", StringComparison.OrdinalIgnoreCase)
                ? "/api/v1/auth/me"
                : "/api/v1/auth/validate-key");

        var isPlatformValidation = validationEndpoint == "/api/v1/auth/validate-key";
        HttpRequestMessage request;
        if (isPlatformValidation)
        {
            request = new HttpRequestMessage(HttpMethod.Post, $"{apiBaseUrl}{validationEndpoint}")
            {
                Content = JsonContent.Create(new { apiKey })
            };
        }
        else
        {
            request = new HttpRequestMessage(HttpMethod.Get, $"{apiBaseUrl}{validationEndpoint}");
            request.Headers.Add("X-Api-Key", apiKey);
        }

        using (request)
        using (var response = await client.SendAsync(request))
        {
            if ((int)response.StatusCode >= 500 || response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                response.EnsureSuccessStatusCode();
            if (!response.IsSuccessStatusCode)
                return new ApiKeyOwner(false);

            // Standalone and custom GET validators retain their status-based access contract.
            // The stock standalone user DTO does not attest email ownership.
            if (!isPlatformValidation)
                return new ApiKeyOwner(true);

            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            var data = GetProperty(body, "data");
            if (GetProperty(body, "success").ValueKind != JsonValueKind.True
                || GetProperty(data, "isValid").ValueKind != JsonValueKind.True)
                return new ApiKeyOwner(false);

            return ReadAccountOwner(GetProperty(data, "user"));
        }
    }

    private static JsonElement GetProperty(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static ApiKeyOwner ReadAccountOwner(JsonElement user)
    {
        var id = GetProperty(user, "userId");
        if (id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var userId) || userId == Guid.Empty)
            return new ApiKeyOwner(true);

        var email = GetProperty(user, "email");
        return new ApiKeyOwner(true, userId.ToString(), email.ValueKind == JsonValueKind.String ? email.GetString() : null,
            GetProperty(user, "emailVerified").ValueKind == JsonValueKind.True);
    }

    private static OidcUserClaims BuildClaims(string apiKey, string? userId, string? email, bool emailVerified)
    {
        var hasUser = Guid.TryParse(userId, out var accountId) && accountId != Guid.Empty;
        var verifiedEmail = hasUser && emailVerified && !string.IsNullOrWhiteSpace(email)
            ? email.Trim().ToLowerInvariant()
            : null;
        return new OidcUserClaims
        {
            Sub = hasUser ? accountId.ToString() : OidcUserClaims.SubjectFromApiKey(apiKey),
            Email = verifiedEmail,
            EmailVerified = verifiedEmail != null,
            IdentityEvidenceChecked = true
        };
    }

    /// <summary>
    /// Gets page policy from the SSO service while tolerating older test mocks
    /// that only set up GetEnabledProviders.
    /// </summary>
    private static async Task<McpAuthPageOptions> ResolveAuthPageOptionsAsync(IMcpSSOService mcpSSOService)
    {
        var optionsTask = mcpSSOService.GetAuthPageOptionsAsync();
        var options = optionsTask is null ? null : await optionsTask;
        return options ?? new McpAuthPageOptions
        {
            SsoProviders = mcpSSOService.GetEnabledProviders()
        };
    }

    private static bool IsIPv6LoopbackRedirect(Uri uri)
    {
        var original = uri.OriginalString;
        if (uri.HostNameType != UriHostNameType.IPv6 || uri.IdnHost != "::1" ||
            !original.StartsWith("http://[", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Uri can normalize the text after a closing bracket into the path. Check the
        // original authority boundary before treating the parsed address as loopback.
        var afterAddress = original.AsSpan(original.IndexOf(']') + 1);
        var pathStart = afterAddress.IndexOfAny('/', '?', '#');
        var port = pathStart < 0 ? afterAddress : afterAddress[..pathStart];
        return port.IsEmpty || (port[0] == ':' && port.Length > 1 &&
            port[1..].IndexOfAnyExceptInRange('0', '9') < 0);
    }

    /// <summary>
    /// Validates redirect URIs per RFC 8252: allows loopback redirects (§7.3)
    /// and private-use URI schemes for native apps (§7.1).
    /// PKCE (required on this endpoint) protects against interception regardless of redirect method.
    ///
    /// Provider-hosted HTTPS callbacks (Claude, ChatGPT, Cursor cloud agents, ...) are matched by
    /// <see cref="HostedConnectorCallbackPolicy"/>, whose allowlist is configurable — see
    /// <see cref="HostedConnectorCallbackPolicy.ConfigurationKey"/>. Onboarding a new hosted
    /// connector is a config change, not a code change.
    ///
    /// The policy is passed in, not resolved here, and the caller resolves it with
    /// GetRequiredService: there is exactly ONE way this allowlist gets built. An earlier draft
    /// fell back to building a policy straight from configuration when nothing was registered,
    /// which meant production ran the registered singleton while every test ran the fallback —
    /// a missing registration must fail fast, not silently diverge.
    /// </summary>
    private static bool IsAllowedRedirectUri(
        string redirectUri,
        HostedConnectorCallbackPolicy hostedCallbackPolicy)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri))
            return false;

        // Hosted web connectors use provider-owned HTTPS callbacks, matched against the allowlist
        // parsed and logged once at startup.
        if (hostedCallbackPolicy.IsAllowed(uri))
            return true;

        // Loopback redirects (RFC 8252 §7.3)
        if (uri.Scheme == Uri.UriSchemeHttp &&
            (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             IsIPv6LoopbackRedirect(uri)))
        {
            return true;
        }

        // Private-use URI schemes for native apps (RFC 8252 §7.1)
        // e.g. cursor://mcp/oauth/callback, warp://mcp/oauth2callback, vscode://..., etc.
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return true;

        return false;
    }
}
