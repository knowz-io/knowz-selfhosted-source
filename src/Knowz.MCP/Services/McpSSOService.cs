using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

namespace Knowz.MCP.Services;

/// <summary>
/// MCP SSO callback handler.
///
/// <para>
/// <b>Scale-out safe (OPS_ZeroDowntimeDeploys R17, REFACTOR_McpSsoStateRedisBackplane):</b>
/// the OIDC state (single-use, 10 min absolute TTL) and the OIDC discovery + JWKS
/// documents (60 min TTL) are shared by every MCP copy, so the identity-provider callback
/// may land on any copy. With Redis the state is a plain string key written with SET EX and
/// consumed atomically with GETDEL on the shared multiplexer; without Redis it goes through
/// <see cref="IDistributedCache"/>. When Redis throws, state falls back to this process,
/// which only works if the callback returns to the same copy.
/// </para>
/// </summary>
public class McpSSOService : IMcpSSOService
{
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<McpSSOService> _logger;
    private readonly bool _isSelfHosted;
    private readonly IOAuthService? _oauthService;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Shared SSO state + OIDC discovery cache (see class remarks). Keys live under the
    // cache InstanceName ("mcp:"), e.g. "mcp:sso:state:{state}".
    private readonly IDistributedCache _cache;
    private readonly IConnectionMultiplexer? _redis;
    // Same "mcp:" prefix the RedisCache InstanceName applies to cache keys.
    private const string RedisKeyPrefix = "mcp:";
    internal const string StateKeyPrefix = "sso:state:";
    internal const string OidcKeyPrefix = "sso:oidc:";
    private const int StateExpirationMinutes = 10;
    private const int OidcCacheTtlMinutes = 60;
    private const string MicrosoftConsumerTenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";
    private const string EmailUnverifiedErrorMessage =
        "Authentication failed. Your email address could not be verified with the identity provider.";

    // Fallback used only while the distributed cache throws (Redis unreachable).
    private readonly ConcurrentDictionary<string, (McpSSOState Data, DateTime ExpiresAt)> _fallbackStates = new();

    // Self-hosted SSO config cache (fetched from self-hosted API)
    private (List<SelfHostedSSOProviderConfig> Providers, DateTime FetchedAt)? _selfHostedSSOConfigCache;
    private const int SelfHostedConfigCacheTtlMinutes = 5;

    // Platform MCP auth config cache (fetched from platform API)
    private (PlatformMcpSsoConfig Config, DateTime FetchedAt)? _platformMcpSsoConfigCache;
    private const int PlatformConfigCacheTtlSeconds = 60;

    public McpSSOService(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        ILogger<McpSSOService> logger,
        IDistributedCache? cache = null,
        IConnectionMultiplexer? redis = null,
        IOAuthService? oauthService = null)
    {
        _redis = redis;
        _oauthService = oauthService;
        _configuration = configuration;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _cache = cache ?? new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        _isSelfHosted = (_configuration["MCP:BackendMode"] ?? "proxy")
            .Equals("selfhosted", StringComparison.OrdinalIgnoreCase);
    }

    public List<McpSSOProvider> GetEnabledProviders()
    {
        return GetAuthPageOptionsAsync().GetAwaiter().GetResult().SsoProviders;
    }

    public async Task<McpAuthPageOptions> GetAuthPageOptionsAsync(CancellationToken ct = default)
    {
        if (_isSelfHosted)
        {
            return new McpAuthPageOptions
            {
                ShowPasswordLogin = true,
                ShowApiKeyLogin = true,
                SsoProviders = GetSelfHostedProviders()
            };
        }

        var platformConfig = await FetchPlatformMcpSsoConfigAsync(ct);
        if (platformConfig is not null)
            return MapPlatformAuthPageOptions(platformConfig);

        if (IsPlatformMcpConfigEndpointConfigured())
            return PlatformConfigUnavailableOptions();

        return BuildLocalPlatformAuthPageOptions();
    }

    private McpAuthPageOptions BuildLocalPlatformAuthPageOptions()
    {
        var isEnabled = _configuration.GetValue<bool>("PlatformSSO:Enabled");
        var isForced = _configuration.GetValue<bool>("PlatformSSO:Forced") ||
            _configuration.GetValue<bool>("PlatformSSO__Forced");
        if (!isEnabled && !isForced)
        {
            return new McpAuthPageOptions
            {
                ShowPasswordLogin = true,
                ShowApiKeyLogin = true
            };
        }

        var providers = new List<McpSSOProvider>();

        if (!string.IsNullOrEmpty(_configuration["PlatformSSO:Microsoft:ClientId"]))
        {
            providers.Add(new McpSSOProvider
            {
                Provider = "Microsoft",
                DisplayName = isForced
                    ? BuildForcedDisplayName()
                    : "Sign in with Microsoft",
                IsForcedDefault = isForced
            });
        }

        if (!isForced && !string.IsNullOrEmpty(_configuration["PlatformSSO:Google:ClientId"]))
            providers.Add(new McpSSOProvider { Provider = "Google", DisplayName = "Sign in with Google" });

        return new McpAuthPageOptions
        {
            ForcedSso = isForced,
            ShowPasswordLogin = !isForced,
            ShowApiKeyLogin = true,
            ConfigurationStatus = isForced && providers.Count == 0 ? "misconfigured" : isForced ? "available" : "disabled",
            OrganizationName = _configuration["PlatformSSO:OrganizationName"] ?? _configuration["PlatformSSO__OrganizationName"],
            SsoProviders = providers
        };
    }

    private static McpAuthPageOptions MapPlatformAuthPageOptions(PlatformMcpSsoConfig config)
    {
        return new McpAuthPageOptions
        {
            ForcedSso = config.Forced,
            ShowPasswordLogin = config.ShowPasswordLogin,
            ShowApiKeyLogin = config.ShowApiKeyLogin,
            ConfigurationStatus = config.ConfigurationStatus,
            ErrorCode = config.ErrorCode,
            OrganizationName = config.OrganizationName,
            SsoProviders = config.Providers.Select(p => new McpSSOProvider
            {
                Provider = p.Provider,
                DisplayName = p.DisplayName,
                IsForcedDefault = p.IsForcedDefault
            }).ToList()
        };
    }

    private static McpAuthPageOptions PlatformConfigUnavailableOptions()
    {
        return new McpAuthPageOptions
        {
            ForcedSso = true,
            ShowPasswordLogin = false,
            ShowApiKeyLogin = true,
            ConfigurationStatus = "unavailable",
            ErrorCode = "PLATFORM_SSO_CONFIG_UNAVAILABLE"
        };
    }

    private string BuildForcedDisplayName()
    {
        var orgName = _configuration["PlatformSSO:OrganizationName"] ?? _configuration["PlatformSSO__OrganizationName"];
        return string.IsNullOrWhiteSpace(orgName)
            ? "Sign in with your organization"
            : $"Sign in to {orgName}";
    }

    public async Task<McpSSOStartResult> StartSSOFlowAsync(string provider, string requestId, string callbackUrl, string? issuerBaseUrl = null)
    {
        var providerConfig = await ResolveProviderConfigAsync(provider);
        if (providerConfig is null ||
            string.IsNullOrEmpty(providerConfig.ClientId) ||
            string.IsNullOrEmpty(providerConfig.Authority))
        {
            return new McpSSOStartResult { Success = false, ErrorMessage = $"SSO not configured for {provider}" };
        }

        // Generate PKCE
        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = GenerateCodeChallenge(codeVerifier);
        var state = GenerateSecureRandomString(32);
        var nonce = GenerateSecureRandomString(32);

        // Store state linking OIDC state to MCP requestId (shared across MCP copies)
        await StoreStateAsync(state, new McpSSOState
        {
            Provider = provider,
            RequestId = requestId,
            CodeVerifier = codeVerifier,
            Nonce = nonce,
            CallbackUrl = callbackUrl,
            IssuerBaseUrl = issuerBaseUrl,
        });

        // Fetch OIDC discovery
        var oidcConfig = await GetOidcConfigurationAsync(providerConfig.Authority);

        var authUrl = $"{oidcConfig.AuthorizationEndpoint}" +
            $"?client_id={Uri.EscapeDataString(providerConfig.ClientId)}" +
            $"&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(callbackUrl)}" +
            $"&scope={Uri.EscapeDataString("openid email profile")}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&nonce={Uri.EscapeDataString(nonce)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256" +
            $"&response_mode=query";

        return new McpSSOStartResult { Success = true, AuthorizationUrl = authUrl };
    }

    public async Task<McpSSOCallbackResult> HandleSSOCallbackAsync(string code, string state)
    {
        // 1. Retrieve and remove state (single-use)
        var ssoState = await ConsumeStateAsync(state);
        if (ssoState is null)
            return new McpSSOCallbackResult { Success = false, ErrorMessage = "Invalid or expired SSO state" };
        var providerConfig = await ResolveProviderConfigAsync(ssoState.Provider);

        if (providerConfig is null ||
            string.IsNullOrEmpty(providerConfig.ClientId) ||
            string.IsNullOrEmpty(providerConfig.Authority) ||
            (providerConfig.RequiresClientSecret && string.IsNullOrEmpty(providerConfig.ClientSecret)))
        {
            ClearPlatformMcpSsoConfigCache();
            return new McpSSOCallbackResult { Success = false, ErrorMessage = "SSO configuration incomplete" };
        }

        // 2. Exchange authorization code for tokens
        var oidcConfig = await GetOidcConfigurationAsync(providerConfig.Authority);
        var httpClient = _httpClientFactory.CreateClient();

        var tokenRequestBody = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = ssoState.CallbackUrl,
            ["client_id"] = providerConfig.ClientId,
            ["code_verifier"] = ssoState.CodeVerifier,
        };

        if (providerConfig.RequiresClientSecret && !string.IsNullOrEmpty(providerConfig.ClientSecret))
            tokenRequestBody["client_secret"] = providerConfig.ClientSecret;

        var tokenResponse = await httpClient.PostAsync(
            oidcConfig.TokenEndpoint,
            new FormUrlEncodedContent(tokenRequestBody));

        if (!tokenResponse.IsSuccessStatusCode)
        {
            var error = await tokenResponse.Content.ReadAsStringAsync();
            _logger.LogWarning("MCP SSO token exchange failed for provider {Provider}: {Error}",
                ssoState.Provider, error);
            ClearPlatformMcpSsoConfigCache();
            return new McpSSOCallbackResult { Success = false, ErrorMessage = "Authentication failed" };
        }

        var tokenJson = await tokenResponse.Content.ReadAsStringAsync();
        var tokenDoc = JsonDocument.Parse(tokenJson);

        if (!tokenDoc.RootElement.TryGetProperty("id_token", out var idTokenEl))
        {
            ClearPlatformMcpSsoConfigCache();
            return new McpSSOCallbackResult { Success = false, ErrorMessage = "No ID token returned" };
        }

        // 3. Validate ID token, enforce email verification, and extract email
        var validated = await ValidateAndExtractEmailAsync(
            idTokenEl.GetString()!, providerConfig, ssoState.Nonce);

        if (string.IsNullOrEmpty(validated.Email) || !validated.EmailVerified)
            return new McpSSOCallbackResult
            {
                Success = false,
                ErrorMessage = validated.ErrorMessage ?? "No email found in ID token"
            };

        var email = validated.Email;

        if (McpDelegatedOAuthClient.IsEnabled(_configuration))
        {
            var grantRequest = _oauthService?.GetAuthorizationRequest(ssoState.RequestId);
            var delegated = new McpDelegatedOAuthClient(_configuration, _httpClientFactory);
            var grantCode = grantRequest is null ? null : await delegated.SsoCodeAsync(grantRequest, email,
                ssoState.Provider, validated.EmailVerified, validated.ForcedSsoTrusted, CancellationToken.None);
            return new McpSSOCallbackResult
            {
                Success = grantCode is not null,
                ErrorMessage = grantCode is null ? "Unable to authorize the SSO session. Please sign in again." : null,
                RequestId = ssoState.RequestId,
                DelegatedCode = grantCode?.Code,
                IssuerBaseUrl = ssoState.IssuerBaseUrl
            };
        }

        // 4. Resolve email to API key via platform internal endpoint
        var (apiKey, userId, canonicalEmail, emailVerified) = await ResolveEmailToApiKeyAsync(
            email,
            ssoState.Provider,
            validated.EmailVerified,
            validated.ForcedSsoTrusted);

        if (string.IsNullOrEmpty(apiKey))
            return new McpSSOCallbackResult
            {
                Success = false,
                ErrorMessage = "No Knowz account found for this email. Please register first."
            };

        _logger.LogInformation("MCP SSO completed for email {Email} via {Provider}", email, ssoState.Provider);

        return new McpSSOCallbackResult
        {
            Success = true,
            RequestId = ssoState.RequestId,
            ApiKey = apiKey,
            Email = canonicalEmail,
            EmailVerified = emailVerified,
            UserId = userId,
            IssuerBaseUrl = ssoState.IssuerBaseUrl,
        };
    }

    // ==================== Private Helpers ====================

    private async Task<PlatformMcpSsoProviderConfig?> ResolveProviderConfigAsync(string provider)
    {
        if (_isSelfHosted)
        {
            var selfHostedConfig = GetCachedSelfHostedConfig(provider);
            return selfHostedConfig is null
                ? null
                : new PlatformMcpSsoProviderConfig
                {
                    Provider = selfHostedConfig.Provider,
                    DisplayName = selfHostedConfig.DisplayName,
                    ClientId = selfHostedConfig.ClientId,
                    ClientSecret = selfHostedConfig.ClientSecret,
                    RequiresClientSecret = selfHostedConfig.RequiresClientSecret,
                    Authority = selfHostedConfig.Authority,
                    AllowedTenantIds = new List<string>(selfHostedConfig.AllowedTenantIds)
                };
        }

        var platformConfig = await FetchPlatformMcpSsoConfigAsync();
        var platformProvider = platformConfig?.Providers.FirstOrDefault(p =>
            p.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));
        if (platformProvider is not null)
            return platformProvider;

        if (IsPlatformMcpConfigEndpointConfigured())
            return null;

        return BuildLocalProviderConfig(provider);
    }

    private PlatformMcpSsoProviderConfig? BuildLocalProviderConfig(string provider)
    {
        return provider.ToLowerInvariant() switch
        {
            "microsoft" => new PlatformMcpSsoProviderConfig
            {
                Provider = "Microsoft",
                DisplayName = "Sign in with Microsoft",
                ClientId = _configuration["PlatformSSO:Microsoft:ClientId"] ?? string.Empty,
                ClientSecret = _configuration["PlatformSSO:Microsoft:ClientSecret"],
                RequiresClientSecret = true,
                Authority = "https://login.microsoftonline.com/common/v2.0"
            },
            "google" => new PlatformMcpSsoProviderConfig
            {
                Provider = "Google",
                DisplayName = "Sign in with Google",
                ClientId = _configuration["PlatformSSO:Google:ClientId"] ?? string.Empty,
                ClientSecret = _configuration["PlatformSSO:Google:ClientSecret"],
                RequiresClientSecret = true,
                Authority = "https://accounts.google.com"
            },
            _ => null
        };
    }

    /// <summary>
    /// OIDC discovery + JWKS for <paramref name="authority"/>. The raw documents are cached in the
    /// shared cache for 60 minutes so every MCP copy reuses one fetch; the configuration is rebuilt
    /// from them the same way <see cref="OpenIdConnectConfigurationRetriever"/> does.
    /// </summary>
    private async Task<OpenIdConnectConfiguration> GetOidcConfigurationAsync(string authority)
    {
        var key = OidcKeyPrefix + authority;
        try
        {
            var cachedJson = await _cache.GetStringAsync(key);
            if (cachedJson != null)
            {
                var cached = JsonSerializer.Deserialize<CachedOidcDocuments>(cachedJson, JsonOptions);
                if (cached is not null && !string.IsNullOrEmpty(cached.Discovery))
                    return BuildOidcConfiguration(cached);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Shared cache unavailable reading OIDC discovery for {Authority}; fetching directly", authority);
        }

        var retriever = new HttpDocumentRetriever(_httpClientFactory.CreateClient());
        var metadataAddress = authority.TrimEnd('/') + "/.well-known/openid-configuration";
        var documents = new CachedOidcDocuments
        {
            Discovery = await retriever.GetDocumentAsync(metadataAddress, CancellationToken.None)
        };
        var config = OpenIdConnectConfiguration.Create(documents.Discovery);
        if (!string.IsNullOrEmpty(config.JwksUri))
            documents.Jwks = await retriever.GetDocumentAsync(config.JwksUri, CancellationToken.None);

        try
        {
            await _cache.SetStringAsync(key, JsonSerializer.Serialize(documents, JsonOptions),
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(OidcCacheTtlMinutes)
                });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Shared cache unavailable storing OIDC discovery for {Authority}", authority);
        }

        return BuildOidcConfiguration(documents);
    }

    private static OpenIdConnectConfiguration BuildOidcConfiguration(CachedOidcDocuments documents)
    {
        var config = OpenIdConnectConfiguration.Create(documents.Discovery);
        if (!string.IsNullOrEmpty(documents.Jwks))
        {
            config.JsonWebKeySet = new JsonWebKeySet(documents.Jwks);
            foreach (var signingKey in config.JsonWebKeySet.GetSigningKeys())
                config.SigningKeys.Add(signingKey);
        }
        return config;
    }

    private sealed class CachedOidcDocuments
    {
        public string Discovery { get; set; } = string.Empty;
        public string? Jwks { get; set; }
    }

    private async Task StoreStateAsync(string state, McpSSOState data)
    {
        var json = JsonSerializer.Serialize(data, JsonOptions);
        var ttl = TimeSpan.FromMinutes(StateExpirationMinutes);
        try
        {
            if (_redis != null)
            {
                await _redis.GetDatabase().StringSetAsync(RedisKeyPrefix + StateKeyPrefix + state, json, ttl);
            }
            else
            {
                await _cache.SetStringAsync(StateKeyPrefix + state, json,
                    new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Shared cache unavailable storing MCP SSO state; falling back to this copy only (callback must return here)");
            CleanupExpiredFallbackStates();
            _fallbackStates[state] = (data, DateTime.UtcNow.AddMinutes(StateExpirationMinutes));
        }
    }

    /// <summary>
    /// Reads and deletes the state (single use). With Redis: GETDEL, so exactly one copy can consume a
    /// state. Without Redis (single copy): get, then a best-effort remove whose failure never rejects a
    /// valid login (the entry still expires after 10 minutes).
    /// </summary>
    private async Task<McpSSOState?> ConsumeStateAsync(string state)
    {
        if (string.IsNullOrEmpty(state))
            return null;

        try
        {
            string? json;
            if (_redis != null)
            {
                json = await _redis.GetDatabase().StringGetDeleteAsync(RedisKeyPrefix + StateKeyPrefix + state);
            }
            else
            {
                var key = StateKeyPrefix + state;
                json = await _cache.GetStringAsync(key);
                if (json != null)
                {
                    try
                    {
                        await _cache.RemoveAsync(key);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Could not delete consumed MCP SSO state; it expires on its own");
                    }
                }
            }

            if (json != null)
                return JsonSerializer.Deserialize<McpSSOState>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Shared cache unavailable reading MCP SSO state; checking this copy's fallback");
        }

        if (_fallbackStates.TryRemove(state, out var entry) && entry.ExpiresAt >= DateTime.UtcNow)
            return entry.Data;

        return null;
    }

    private sealed record ValidatedIdTokenEmail(
        string? Email,
        bool EmailVerified,
        bool ForcedSsoTrusted,
        string? ErrorMessage);

    private async Task<ValidatedIdTokenEmail> ValidateAndExtractEmailAsync(
        string idToken, PlatformMcpSsoProviderConfig providerConfig, string expectedNonce)
    {
        try
        {
            var oidcConfig = await GetOidcConfigurationAsync(providerConfig.Authority);

            var validationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidAudience = providerConfig.ClientId,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = oidcConfig.SigningKeys,
                ClockSkew = TimeSpan.FromMinutes(5),
            };

            // Microsoft "common" endpoint uses tenant-specific issuers
            if (IsMicrosoftProvider(providerConfig.Provider))
            {
                validationParameters.IssuerValidator = (issuer, token, parameters) =>
                {
                    if (issuer.StartsWith("https://login.microsoftonline.com/", StringComparison.OrdinalIgnoreCase) &&
                        issuer.EndsWith("/v2.0", StringComparison.OrdinalIgnoreCase))
                    {
                        if (providerConfig.AllowedTenantIds.Count > 0)
                        {
                            var issuerTenant = ExtractMicrosoftTenantSegment(issuer);
                            if (string.IsNullOrWhiteSpace(issuerTenant) ||
                                !providerConfig.AllowedTenantIds.Contains(issuerTenant, StringComparer.OrdinalIgnoreCase))
                            {
                                throw new SecurityTokenInvalidIssuerException($"Issuer tenant not allowed: {issuer}");
                            }
                        }

                        return issuer;
                    }
                    throw new SecurityTokenInvalidIssuerException($"Invalid issuer: {issuer}");
                };
            }
            else
            {
                validationParameters.ValidIssuer = providerConfig.Authority;
            }

            var handler = new JwtSecurityTokenHandler();
            handler.ValidateToken(idToken, validationParameters, out var validatedToken);

            var jwt = (JwtSecurityToken)validatedToken;

            // Validate nonce
            var tokenNonce = jwt.Claims.FirstOrDefault(c => c.Type == "nonce")?.Value;
            if (tokenNonce != expectedNonce)
            {
                _logger.LogWarning("MCP SSO nonce mismatch for provider {Provider}", providerConfig.Provider);
                return new ValidatedIdTokenEmail(null, false, false, "Authentication failed");
            }

            if (IsMicrosoftProvider(providerConfig.Provider) &&
                !ValidateMicrosoftTenantAndRestrictions(jwt, providerConfig))
            {
                return new ValidatedIdTokenEmail(null, false, false, "Authentication failed");
            }

            // Extract email from claims (try multiple claim types)
            var email = jwt.Claims.FirstOrDefault(c => c.Type == "email")?.Value
                ?? jwt.Claims.FirstOrDefault(c => c.Type == "preferred_username")?.Value
                ?? jwt.Claims.FirstOrDefault(c => c.Type == "upn")?.Value;

            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            {
                return new ValidatedIdTokenEmail(null, false, false, "No email found in ID token");
            }

            // B3-R8-C1: Enforce strict ID token email verification (matching OAuthFlowService semantics).
            // Prevents Microsoft Entra /common nOAuth and unverified OIDC email spoofing.
            var emailVerifiedRaw = jwt.Claims.FirstOrDefault(c => c.Type == "email_verified")?.Value;
            var xmsEdovRaw = jwt.Claims.FirstOrDefault(c => c.Type == "xms_edov")?.Value;
            var tid = jwt.Claims.FirstOrDefault(c => c.Type == "tid")?.Value;

            var hasEmailVerifiedClaim = !string.IsNullOrWhiteSpace(emailVerifiedRaw);
            var isEmailVerifiedTrue = bool.TryParse(emailVerifiedRaw, out var parsedEmailVerified) && parsedEmailVerified;
            var isEmailVerifiedExplicitFalse = hasEmailVerifiedClaim && !isEmailVerifiedTrue;

            var hasXmsEdovClaim = !string.IsNullOrWhiteSpace(xmsEdovRaw);
            var isXmsEdovTrue = string.Equals(xmsEdovRaw, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(xmsEdovRaw, "true", StringComparison.OrdinalIgnoreCase);
            var isXmsEdovExplicitFalse = hasXmsEdovClaim && !isXmsEdovTrue;

            // Explicit false/0 on either claim always fails closed, including forced enterprise SSO.
            if (isEmailVerifiedExplicitFalse || isXmsEdovExplicitFalse)
            {
                _logger.LogWarning(
                    "MCP SSO rejected unverified email token for provider {Provider}: explicit unverified claim",
                    providerConfig.Provider);
                return new ValidatedIdTokenEmail(null, false, false, EmailUnverifiedErrorMessage);
            }

            var isForcedPinnedMicrosoftTenant = IsMicrosoftProvider(providerConfig.Provider)
                && providerConfig.IsForcedDefault
                && providerConfig.AllowedTenantIds.Count > 0;

            bool isEmailVerified;
            if (IsMicrosoftProvider(providerConfig.Provider))
            {
                var isConsumerMsa = string.Equals(tid, MicrosoftConsumerTenantId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(jwt.Issuer)
                        && jwt.Issuer.Contains(MicrosoftConsumerTenantId, StringComparison.OrdinalIgnoreCase));

                // Microsoft Entra: require xms_edov == 1/true (domain owner verified),
                // or explicit email_verified == true on a non-consumer Entra tenant issuer.
                isEmailVerified = isXmsEdovTrue || (isEmailVerifiedTrue && !isConsumerMsa);

                if (!isEmailVerified && !isForcedPinnedMicrosoftTenant)
                {
                    _logger.LogWarning(
                        "MCP SSO rejected unverified Microsoft Entra email token (missing xms_edov=1 / verified enterprise email claim)");
                    return new ValidatedIdTokenEmail(null, false, false, EmailUnverifiedErrorMessage);
                }
            }
            else
            {
                // Google & all other OIDC providers strictly require email_verified == true.
                isEmailVerified = isEmailVerifiedTrue;
                if (!isEmailVerified)
                {
                    _logger.LogWarning(
                        "MCP SSO rejected unverified email token for provider {Provider}",
                        providerConfig.Provider);
                    return new ValidatedIdTokenEmail(null, false, false, EmailUnverifiedErrorMessage);
                }
            }

            return new ValidatedIdTokenEmail(
                email,
                EmailVerified: isEmailVerified || isForcedPinnedMicrosoftTenant,
                ForcedSsoTrusted: isForcedPinnedMicrosoftTenant,
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MCP SSO ID token validation failed for provider {Provider}", providerConfig.Provider);
            return new ValidatedIdTokenEmail(null, false, false, "Authentication failed");
        }
    }

    private bool ValidateMicrosoftTenantAndRestrictions(
        JwtSecurityToken jwt,
        PlatformMcpSsoProviderConfig providerConfig)
    {
        if (providerConfig.AllowedTenantIds.Count > 0)
        {
            var tid = jwt.Claims.FirstOrDefault(c => c.Type == "tid")?.Value;
            if (string.IsNullOrWhiteSpace(tid) ||
                !providerConfig.AllowedTenantIds.Contains(tid, StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "MCP SSO rejected Microsoft token because tenant id {TenantId} is not allowed",
                    tid ?? "<missing>");
                return false;
            }

            var issuerTenant = ExtractMicrosoftTenantSegment(jwt.Issuer);
            if (!string.IsNullOrWhiteSpace(issuerTenant) &&
                !string.Equals(issuerTenant, tid, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "MCP SSO rejected Microsoft token because issuer tenant {IssuerTenant} does not match tid {TenantId}",
                    issuerTenant, tid);
                return false;
            }
        }

        if (providerConfig.RequiredGroupIds.Count > 0)
        {
            if (HasMicrosoftGroupsOverage(jwt))
            {
                _logger.LogWarning("MCP SSO rejected Microsoft token because groups overage is unsupported");
                return false;
            }

            var tokenGroups = jwt.Claims
                .Where(c => c.Type == "groups")
                .Select(c => c.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (!tokenGroups.Overlaps(providerConfig.RequiredGroupIds))
            {
                _logger.LogWarning("MCP SSO rejected Microsoft token because required groups are missing");
                return false;
            }
        }

        if (providerConfig.RequiredAppRoleNames.Count > 0)
        {
            var tokenRoles = jwt.Claims
                .Where(c => c.Type is "roles" or "role" ||
                    c.Type == "http://schemas.microsoft.com/ws/2008/06/identity/claims/role")
                .Select(c => c.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (!tokenRoles.Overlaps(providerConfig.RequiredAppRoleNames))
            {
                _logger.LogWarning("MCP SSO rejected Microsoft token because required app roles are missing");
                return false;
            }
        }

        return true;
    }

    private static bool HasMicrosoftGroupsOverage(JwtSecurityToken jwt)
    {
        if (jwt.Claims.Any(c => c.Type == "hasgroups"))
            return true;

        return jwt.Payload.TryGetValue("_claim_names", out var claimNames) &&
            claimNames?.ToString()?.Contains("groups", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool IsMicrosoftProvider(string provider)
        => provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
            provider.Equals("MicrosoftEntraId", StringComparison.OrdinalIgnoreCase);

    private async Task<(string? ApiKey, string? UserId, string? Email, bool EmailVerified)> ResolveEmailToApiKeyAsync(
        string email,
        string provider,
        bool emailVerified,
        bool forcedSso)
    {
        var platformUrl = _configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured");
        var serviceKey = _configuration["MCP:ServiceKey"];

        if (string.IsNullOrEmpty(serviceKey))
        {
            _logger.LogError("MCP:ServiceKey not configured -- cannot resolve SSO email to API key");
            return (null, null, null, false);
        }

        var httpClient = _httpClientFactory.CreateClient("McpApiClient");
        var request = new HttpRequestMessage(HttpMethod.Post, $"{platformUrl}/api/v1/internal/sso/resolve")
        {
            Content = JsonContent.Create(new { email, provider, emailVerified, forcedSso })
        };
        request.Headers.Add("X-Service-Key", serviceKey);

        try
        {
            var response = await httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("Platform SSO resolve failed: {Status} {Error}",
                    response.StatusCode, errorBody);
                return (null, null, null, false);
            }

            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (body.TryGetProperty("data", out var data) &&
                data.TryGetProperty("apiKey", out var apiKeyEl))
            {
                var userId = data.TryGetProperty("userId", out var userIdEl) && userIdEl.ValueKind == JsonValueKind.String
                    ? userIdEl.GetString()
                    : null;
                var canonicalEmail = data.TryGetProperty("email", out var emailEl) && emailEl.ValueKind == JsonValueKind.String
                    ? emailEl.GetString()
                    : null;
                var resolvedEmailVerified = data.TryGetProperty("emailVerified", out var verifiedEl)
                    && verifiedEl.ValueKind == JsonValueKind.True;
                return (apiKeyEl.GetString(), userId, canonicalEmail, resolvedEmailVerified);
            }

            return (null, null, null, false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve SSO email to API key via platform API");
            return (null, null, null, false);
        }
    }

    private async Task<PlatformMcpSsoConfig?> FetchPlatformMcpSsoConfigAsync(CancellationToken ct = default)
    {
        if (_isSelfHosted || !IsPlatformMcpConfigEndpointConfigured())
            return null;

        if (_platformMcpSsoConfigCache.HasValue &&
            (DateTime.UtcNow - _platformMcpSsoConfigCache.Value.FetchedAt).TotalSeconds < PlatformConfigCacheTtlSeconds)
        {
            return _platformMcpSsoConfigCache.Value.Config;
        }

        var platformUrl = _configuration["Knowz:BaseUrl"]!.TrimEnd('/');
        var serviceKey = _configuration["MCP:ServiceKey"]!;

        try
        {
            var httpClient = _httpClientFactory.CreateClient("McpApiClient");
            var request = new HttpRequestMessage(HttpMethod.Get, $"{platformUrl}/api/v1/internal/sso/mcp-config");
            request.Headers.Add("X-Service-Key", serviceKey);

            var response = await httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Failed to fetch platform MCP SSO config: {StatusCode}",
                    response.StatusCode);
                ClearPlatformMcpSsoConfigCache();
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var envelope = JsonSerializer.Deserialize<PlatformMcpSsoConfigEnvelope>(body, JsonOptions);
            if (envelope?.Success != true || envelope.Data is null)
            {
                _logger.LogWarning("Platform MCP SSO config response was unsuccessful or empty");
                ClearPlatformMcpSsoConfigCache();
                return null;
            }

            _platformMcpSsoConfigCache = (envelope.Data, DateTime.UtcNow);
            return envelope.Data;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch platform MCP SSO config");
            ClearPlatformMcpSsoConfigCache();
            return null;
        }
    }

    private void ClearPlatformMcpSsoConfigCache()
        => _platformMcpSsoConfigCache = null;

    private bool IsPlatformMcpConfigEndpointConfigured()
        => !string.IsNullOrWhiteSpace(_configuration["Knowz:BaseUrl"]) &&
            !string.IsNullOrWhiteSpace(_configuration["MCP:ServiceKey"]);

    // ==================== Self-Hosted SSO Config ====================

    /// <summary>
    /// Gets enabled SSO providers from the self-hosted API's internal config endpoint.
    /// Results are cached for 5 minutes.
    /// </summary>
    private List<McpSSOProvider> GetSelfHostedProviders()
    {
        var configs = FetchSelfHostedSSOConfigAsync().GetAwaiter().GetResult();
        return configs.Select(c => new McpSSOProvider
        {
            Provider = c.Provider,
            DisplayName = c.DisplayName,
        }).ToList();
    }

    private SelfHostedSSOProviderConfig? GetCachedSelfHostedConfig(string provider)
    {
        var configs = FetchSelfHostedSSOConfigAsync().GetAwaiter().GetResult();
        return configs.FirstOrDefault(c =>
            c.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<List<SelfHostedSSOProviderConfig>> FetchSelfHostedSSOConfigAsync()
    {
        // Return cached if still valid
        if (_selfHostedSSOConfigCache.HasValue &&
            (DateTime.UtcNow - _selfHostedSSOConfigCache.Value.FetchedAt).TotalMinutes < SelfHostedConfigCacheTtlMinutes)
        {
            return _selfHostedSSOConfigCache.Value.Providers;
        }

        var baseUrl = _configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured");
        var serviceKey = _configuration["MCP:ServiceKey"];

        if (string.IsNullOrEmpty(serviceKey))
        {
            _logger.LogWarning("MCP:ServiceKey not configured -- cannot fetch self-hosted SSO config");
            return new List<SelfHostedSSOProviderConfig>();
        }

        try
        {
            var httpClient = _httpClientFactory.CreateClient("McpApiClient");
            var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/internal/sso/config");
            request.Headers.Add("X-Service-Key", serviceKey);

            var response = await httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to fetch self-hosted SSO config: {Status}", response.StatusCode);
                return _selfHostedSSOConfigCache?.Providers ?? new List<SelfHostedSSOProviderConfig>();
            }

            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            var providers = new List<SelfHostedSSOProviderConfig>();

            if (body.TryGetProperty("data", out var data) &&
                data.TryGetProperty("providers", out var providersEl))
            {
                foreach (var p in providersEl.EnumerateArray())
                {
                    var providerName = p.GetProperty("provider").GetString() ?? "";
                    var authority = p.GetProperty("authority").GetString() ?? "";
                    var allowedTenantIds = new List<string>();

                    if (p.TryGetProperty("allowedTenantIds", out var allowedEl) &&
                        allowedEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in allowedEl.EnumerateArray())
                        {
                            var tenantId = item.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(tenantId) &&
                                !IsWildcardMicrosoftTenant(tenantId) &&
                                !allowedTenantIds.Contains(tenantId, StringComparer.OrdinalIgnoreCase))
                            {
                                allowedTenantIds.Add(tenantId);
                            }
                        }
                    }

                    // Defense-in-depth: if an older self-hosted API omits allowedTenantIds
                    // but emits a single-tenant Microsoft authority GUID, enforce that tenant ID.
                    if (allowedTenantIds.Count == 0 && IsMicrosoftProvider(providerName))
                    {
                        var pinnedAuthorityTenant = ExtractMicrosoftTenantSegment(authority);
                        if (!string.IsNullOrWhiteSpace(pinnedAuthorityTenant) &&
                            !IsWildcardMicrosoftTenant(pinnedAuthorityTenant) &&
                            Guid.TryParse(pinnedAuthorityTenant, out var parsedGuid))
                        {
                            allowedTenantIds.Add(parsedGuid.ToString("D"));
                        }
                    }

                    providers.Add(new SelfHostedSSOProviderConfig
                    {
                        Provider = providerName,
                        DisplayName = p.GetProperty("displayName").GetString() ?? "",
                        ClientId = p.GetProperty("clientId").GetString() ?? "",
                        ClientSecret = p.TryGetProperty("clientSecret", out var cs) ? cs.GetString() : null,
                        RequiresClientSecret = !p.TryGetProperty("requiresClientSecret", out var requiresSecret) ||
                            requiresSecret.GetBoolean(),
                        Authority = authority,
                        AllowedTenantIds = allowedTenantIds,
                    });
                }
            }

            _selfHostedSSOConfigCache = (providers, DateTime.UtcNow);
            return providers;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch self-hosted SSO config");
            return _selfHostedSSOConfigCache?.Providers ?? new List<SelfHostedSSOProviderConfig>();
        }
    }

    private static bool IsWildcardMicrosoftTenant(string value)
        => value.Equals("common", StringComparison.OrdinalIgnoreCase) ||
           value.Equals("organizations", StringComparison.OrdinalIgnoreCase) ||
           value.Equals("consumers", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractMicrosoftTenantSegment(string? authorityOrIssuer)
    {
        if (string.IsNullOrWhiteSpace(authorityOrIssuer) ||
            !Uri.TryCreate(authorityOrIssuer, UriKind.Absolute, out var uri) ||
            !uri.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 && segments[^1].Equals("v2.0", StringComparison.OrdinalIgnoreCase)
            ? segments[0]
            : null;
    }

    private class SelfHostedSSOProviderConfig
    {
        public string Provider { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ClientId { get; set; } = string.Empty;
        public string? ClientSecret { get; set; }
        public bool RequiresClientSecret { get; set; } = true;
        public string Authority { get; set; } = string.Empty;
        public List<string> AllowedTenantIds { get; set; } = new();
    }

    private class PlatformMcpSsoConfigEnvelope
    {
        public bool Success { get; set; }
        public PlatformMcpSsoConfig? Data { get; set; }
    }

    private class PlatformMcpSsoConfig
    {
        public bool Enabled { get; set; }
        public bool Forced { get; set; }
        public bool ShowPasswordLogin { get; set; } = true;
        public bool ShowApiKeyLogin { get; set; } = true;
        public string ConfigurationStatus { get; set; } = "disabled";
        public string? ErrorCode { get; set; }
        public string? OrganizationName { get; set; }
        public List<PlatformMcpSsoProviderConfig> Providers { get; set; } = new();
    }

    private class PlatformMcpSsoProviderConfig
    {
        public string Provider { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ClientId { get; set; } = string.Empty;
        public string? ClientSecret { get; set; }
        public bool RequiresClientSecret { get; set; } = true;
        public string Authority { get; set; } = string.Empty;
        public bool IsForcedDefault { get; set; }
        public List<string> AllowedTenantIds { get; set; } = new();
        public List<string> RequiredGroupIds { get; set; } = new();
        public List<string> RequiredAppRoleNames { get; set; } = new();
    }

    // ==================== PKCE & Crypto ====================

    private static string GenerateCodeVerifier()
    {
        var bytes = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }

    private static string GenerateCodeChallenge(string codeVerifier)
    {
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.ASCII.GetBytes(codeVerifier));
        return Convert.ToBase64String(hash)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }

    private static string GenerateSecureRandomString(int length)
    {
        var bytes = new byte[length];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=')[..length];
    }

    private void CleanupExpiredFallbackStates()
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in _fallbackStates)
        {
            if (kvp.Value.ExpiresAt < now)
                _fallbackStates.TryRemove(kvp.Key, out _);
        }
    }

    private class McpSSOState
    {
        public string Provider { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string CodeVerifier { get; set; } = string.Empty;
        public string Nonce { get; set; } = string.Empty;
        public string CallbackUrl { get; set; } = string.Empty;
        public string? IssuerBaseUrl { get; set; }
    }
}
