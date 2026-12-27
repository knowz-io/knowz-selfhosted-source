using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Knowz.Core.Configuration;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.SelfHosted.Application.Extensions;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Knowz.SelfHosted.Application.Services;

public class SelfHostedSSOService : ISelfHostedSSOService
{
    private readonly SelfHostedDbContext _db;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SelfHostedSSOService> _logger;
    private readonly SelfHostedOptions _options;

    // In-memory state store (self-hosted does not have Redis)
    internal static readonly ConcurrentDictionary<string, (SSOStateData Data, DateTime ExpiresAt)>
        StateStore = new();
    private const int StateExpirationMinutes = 10;

    // OIDC discovery cache
    private static readonly ConcurrentDictionary<string, (OpenIdConnectConfiguration Config, DateTime FetchedAt)>
        OidcConfigCache = new();
    private const int OidcCacheMinutes = 60;
    private const string MicrosoftConsumerTenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";

    public SelfHostedSSOService(
        SelfHostedDbContext db,
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        ILogger<SelfHostedSSOService> logger,
        IOptions<SelfHostedOptions> options)
    {
        _db = db;
        _configuration = configuration;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _options = options.Value;
    }

    public Task<List<SSOProviderInfo>> GetEnabledProvidersAsync()
    {
        var isEnabled = _configuration.GetValue<bool>("SSO:Enabled");
        if (!isEnabled) return Task.FromResult(new List<SSOProviderInfo>());

        var providers = new List<SSOProviderInfo>();

        var msMode = DetectSSOMode("Microsoft");
        if (msMode != SSOMode.Disabled)
        {
            providers.Add(new SSOProviderInfo
            {
                Provider = "Microsoft",
                DisplayName = "Sign in with Microsoft",
                Mode = msMode.ToString(),
            });
        }

        if (!string.IsNullOrEmpty(_configuration["SSO:Google:ClientId"]))
        {
            providers.Add(new SSOProviderInfo
            {
                Provider = "Google",
                DisplayName = "Sign in with Google",
                Mode = "ConfidentialClient",
            });
        }

        return Task.FromResult(providers);
    }

    public async Task<SSOAuthorizeResult> GenerateAuthorizeUrlAsync(string provider, string redirectUri)
    {
        var isEnabled = _configuration.GetValue<bool>("SSO:Enabled");
        if (!isEnabled)
            return new SSOAuthorizeResult { Success = false, ErrorMessage = "SSO is not enabled" };

        // OIDC redirect_uri must be an absolute URL. A relative path here
        // ends up forwarded to the IdP (rejected as AADSTS50011 by Entra
        // and invalid_request by Google) and then re-sent in the token
        // exchange POST, breaking the entire SSO flow.
        if (!Uri.IsWellFormedUriString(redirectUri, UriKind.Absolute))
            return new SSOAuthorizeResult { Success = false, ErrorMessage = "redirectUri must be an absolute URL" };

        var (clientId, authority) = GetProviderConfig(provider);
        if (string.IsNullOrEmpty(clientId))
            return new SSOAuthorizeResult { Success = false, ErrorMessage = $"SSO not configured for {provider}" };

        // Generate PKCE
        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = GenerateCodeChallenge(codeVerifier);
        var state = GenerateSecureRandomString(32);
        var nonce = GenerateSecureRandomString(32);

        // Store state in memory
        CleanupExpiredStates();
        StateStore[state] = (new SSOStateData
        {
            Provider = provider,
            RedirectUri = redirectUri,
            CodeVerifier = codeVerifier,
            Nonce = nonce,
            CreatedAt = DateTime.UtcNow,
        }, DateTime.UtcNow.AddMinutes(StateExpirationMinutes));

        // Fetch OIDC discovery
        var oidcConfig = await GetOidcConfigurationAsync(authority);

        var authUrl = $"{oidcConfig.AuthorizationEndpoint}" +
            $"?client_id={Uri.EscapeDataString(clientId)}" +
            $"&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&scope={Uri.EscapeDataString("openid email profile")}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&nonce={Uri.EscapeDataString(nonce)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256" +
            $"&response_mode=query";

        return new SSOAuthorizeResult
        {
            Success = true,
            AuthorizationUrl = authUrl,
            State = state,
        };
    }

    public async Task<SSOCallbackResult> HandleCallbackAsync(string code, string state)
    {
        // 1. Retrieve and validate state
        if (!StateStore.TryRemove(state, out var stateEntry) || stateEntry.ExpiresAt < DateTime.UtcNow)
            return new SSOCallbackResult { Success = false, ErrorMessage = "Invalid or expired state" };

        var stateData = stateEntry.Data;
        var (clientId, authority) = GetProviderConfig(stateData.Provider);
        var clientSecret = GetClientSecret(stateData.Provider);
        var mode = DetectSSOMode(stateData.Provider);

        if (string.IsNullOrEmpty(clientId))
            return new SSOCallbackResult { Success = false, ErrorMessage = "SSO configuration incomplete" };

        if (mode == SSOMode.Disabled)
            return new SSOCallbackResult { Success = false, ErrorMessage = "SSO configuration incomplete" };

        if (mode == SSOMode.ConfidentialClient && string.IsNullOrEmpty(clientSecret))
            return new SSOCallbackResult { Success = false, ErrorMessage = "SSO configuration incomplete: client secret required for confidential mode" };

        // 2. Exchange code for tokens
        var oidcConfig = await GetOidcConfigurationAsync(authority);

        var tokenRequestBody = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = stateData.RedirectUri,
            ["client_id"] = clientId,
            ["code_verifier"] = stateData.CodeVerifier,
        };

        if (mode == SSOMode.ConfidentialClient)
        {
            tokenRequestBody["client_secret"] = clientSecret!;
        }

        var httpClient = _httpClientFactory.CreateClient();
        var tokenResponse = await httpClient.PostAsync(
            oidcConfig.TokenEndpoint,
            new FormUrlEncodedContent(tokenRequestBody));

        if (!tokenResponse.IsSuccessStatusCode)
        {
            var errorBody = await tokenResponse.Content.ReadAsStringAsync();
            _logger.LogWarning("SSO token exchange failed for {Provider}: {Status} - {Error}",
                stateData.Provider, tokenResponse.StatusCode, errorBody);
            return new SSOCallbackResult { Success = false, ErrorMessage = "Token exchange failed" };
        }

        var tokenResult = await tokenResponse.Content.ReadFromJsonAsync<TokenResponse>();
        if (string.IsNullOrEmpty(tokenResult?.IdToken))
            return new SSOCallbackResult { Success = false, ErrorMessage = "No ID token received" };

        // 3. Validate ID token
        var claims = await ValidateIdTokenAsync(
            tokenResult.IdToken, stateData.Provider, clientId, authority, stateData.Nonce);

        if (claims == null)
            return new SSOCallbackResult { Success = false, ErrorMessage = "ID token validation failed" };

        // 4. Find or create user
        var (user, wasAutoProvisioned) = await FindOrCreateUserAsync(claims, stateData.Provider);

        if (user == null)
            return new SSOCallbackResult
            {
                Success = false,
                ErrorMessage = "No account found. Registration is disabled for SSO users."
            };

        // 5. Resolve live active membership in an active tenant before minting JWT (never trust stale user.TenantId / user.Role)
        var (resolved, failure) = await TenantMembershipResolver.ResolveDefaultActiveMembershipAsync(_db, user);
        if (resolved is null)
        {
            _logger.LogWarning("SSO JWT issuance rejected for user {UserId}: {Failure}", user.Id, failure);
            return new SSOCallbackResult
            {
                Success = false,
                ErrorMessage = "No active tenant membership found for this account."
            };
        }

        var expiresAt = DateTime.UtcNow.AddMinutes(_options.JwtExpirationMinutes);
        var displayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
        var token = JwtTokenHelper.GenerateToken(
            user.Id, displayName, resolved.TenantId, resolved.Role, expiresAt,
            _options.JwtSecret, _options.JwtIssuer, _logger, user.MustChangePassword);

        return new SSOCallbackResult
        {
            Success = true,
            Token = token,
            ExpiresAt = expiresAt,
            Email = user.Email,
            DisplayName = user.DisplayName,
            WasAutoProvisioned = wasAutoProvisioned,
        };
    }

    internal async Task<(User? User, bool WasAutoProvisioned)> FindOrCreateUserAsync(
        ValidatedTokenClaims claims, string provider)
    {
        var normalizedEmail = claims.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        var subjectId = claims.SubjectId?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(normalizedEmail) || string.IsNullOrWhiteSpace(subjectId))
            return (null, false);

        // 1. Try match by OAuthSubjectId + OAuthProvider
        var user = await _db.Users
            .Include(u => u.Tenant)
            .FirstOrDefaultAsync(u => u.OAuthProvider == provider
                                   && u.OAuthSubjectId == subjectId
                                   && u.IsActive);

        if (user != null)
        {
            var (resolved, failure) = await TenantMembershipResolver.ResolveDefaultActiveMembershipAsync(_db, user);
            if (resolved is null)
            {
                _logger.LogWarning("SSO login rejected for user {UserId}: {Failure}", user.Id, failure);
                return (null, false);
            }

            user.LastLoginAt = DateTime.UtcNow;
            user.OAuthEmail = normalizedEmail;
            await _db.SaveChangesAsync();
            return (user, false);
        }

        // 2. Try match by Email
        user = await _db.Users
            .Include(u => u.Tenant)
            .FirstOrDefaultAsync(u => u.Email != null
                                   && u.Email.ToLower() == normalizedEmail
                                   && u.IsActive);

        if (user != null)
        {
            var (resolved, failure) = await TenantMembershipResolver.ResolveDefaultActiveMembershipAsync(_db, user);
            if (resolved is null)
            {
                _logger.LogWarning("SSO login rejected for user {UserId}: {Failure}", user.Id, failure);
                return (null, false);
            }

            // Never overwrite an already-bound OAuthSubjectId / OAuthProvider with a different external subject
            if (!string.IsNullOrWhiteSpace(user.OAuthSubjectId))
            {
                _logger.LogWarning(
                    "SSO account linking rejected for user {UserId}: account is already bound to provider {ExistingProvider}",
                    user.Id, user.OAuthProvider ?? "<unknown>");
                return (null, false);
            }

            var isMicrosoft = provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase);
            var allowedTenantIds = isMicrosoft ? ParseAllowedTenantIds() : new List<Guid>();
            var isPinnedMicrosoftTenant = isMicrosoft
                && allowedTenantIds.Count > 0
                && Guid.TryParse(claims.TenantId, out var claimTid)
                && allowedTenantIds.Contains(claimTid);

            var isPrivileged = user.Role is UserRole.Admin or UserRole.SuperAdmin
                || await _db.UserTenantMemberships.AsNoTracking()
                    .AnyAsync(m => m.UserId == user.Id && m.IsActive &&
                        (m.Role == UserRole.Admin || m.Role == UserRole.SuperAdmin));

            var isPasswordAuthenticated = !string.IsNullOrWhiteSpace(user.PasswordHash)
                && !string.Equals(user.PasswordHash, "SSO_ONLY_NO_PASSWORD", StringComparison.Ordinal);

            if (isPrivileged && claims.EmailVerified != true && !isPinnedMicrosoftTenant)
            {
                _logger.LogWarning(
                    "SSO account linking rejected for privileged user {UserId} via {Provider}: requires pinned tenant allowlist or verified email",
                    user.Id, provider);
                return (null, false);
            }

            if (isPasswordAuthenticated)
            {
                if (isMicrosoft && claims.EmailVerified != true && !isPinnedMicrosoftTenant)
                {
                    _logger.LogWarning(
                        "SSO account linking rejected for password-authenticated user {UserId} via unpinned Microsoft assertion without verified email",
                        user.Id);
                    return (null, false);
                }

                if (!isMicrosoft && claims.EmailVerified == false)
                {
                    _logger.LogWarning(
                        "SSO account linking rejected for password-authenticated user {UserId} via {Provider}: unverified email",
                        user.Id, provider);
                    return (null, false);
                }
            }

            user.OAuthProvider = provider;
            user.OAuthSubjectId = subjectId;
            user.OAuthEmail = normalizedEmail;
            user.LastLoginAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return (user, false);
        }

        // 3. Auto-provision if enabled
        var autoProvision = _configuration.GetValue<bool>("SSO:AutoProvisionUsers");
        if (!autoProvision)
            return (null, false);

        var defaultRoleStr = _configuration["SSO:DefaultRole"] ?? "User";
        if (!Enum.TryParse<UserRole>(defaultRoleStr, true, out var defaultRole))
            defaultRole = UserRole.User;

        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.IsActive);
        if (tenant == null)
        {
            _logger.LogWarning("SSO auto-provisioning rejected: no active tenant exists");
            return (null, false);
        }
        var tenantId = tenant.Id;

        var displayName = claims.DisplayName
            ?? $"{claims.GivenName} {claims.FamilyName}".Trim();
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = normalizedEmail;

        var newUser = new User
        {
            TenantId = tenantId,
            Username = normalizedEmail,
            Email = normalizedEmail,
            DisplayName = displayName,
            PasswordHash = "SSO_ONLY_NO_PASSWORD",
            Role = defaultRole,
            IsActive = true,
            OAuthProvider = provider,
            OAuthSubjectId = subjectId,
            OAuthEmail = normalizedEmail,
            LastLoginAt = DateTime.UtcNow,
        };

        _db.Users.Add(newUser);
        await _db.SaveChangesAsync();

        // Create tenant membership for auto-provisioned user
        var membership = new UserTenantMembership
        {
            UserId = newUser.Id,
            TenantId = tenantId,
            Role = defaultRole,
            IsActive = true,
            JoinedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _db.UserTenantMemberships.Add(membership);
        await _db.SaveChangesAsync();

        // Reload with tenant navigation
        if (tenant != null)
        {
            newUser.Tenant = tenant;
        }

        _logger.LogInformation("Auto-provisioned SSO user {Email} with role {Role}", normalizedEmail, defaultRole);
        return (newUser, true);
    }

    internal async Task<ValidatedTokenClaims?> ValidateIdTokenAsync(
        string idToken, string provider, string clientId, string authority, string expectedNonce)
    {
        try
        {
            var oidcConfig = await GetOidcConfigurationAsync(authority);

            var validationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidAudience = clientId,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = oidcConfig.SigningKeys,
                ClockSkew = TimeSpan.FromMinutes(5)
            };

            // Microsoft "common" endpoint: issuer varies per tenant
            if (provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) &&
                authority.Contains("/common/", StringComparison.OrdinalIgnoreCase))
            {
                validationParameters.ValidateIssuer = true;
                validationParameters.IssuerValidator = (issuer, _, _) =>
                {
                    if (Uri.TryCreate(issuer, UriKind.Absolute, out var uri) &&
                        uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                        uri.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) &&
                        uri.AbsolutePath.EndsWith("/v2.0", StringComparison.OrdinalIgnoreCase))
                    {
                        return issuer;
                    }
                    throw new SecurityTokenInvalidIssuerException($"Invalid issuer: {issuer}");
                };
            }
            else if (provider.Equals("Google", StringComparison.OrdinalIgnoreCase))
            {
                validationParameters.ValidIssuer = "https://accounts.google.com";
            }
            else
            {
                // Specific Microsoft tenant
                validationParameters.ValidIssuer = oidcConfig.Issuer;
            }

            var tokenHandler = new JwtSecurityTokenHandler();
            var principal = tokenHandler.ValidateToken(idToken, validationParameters, out var validatedToken);
            var jwt = validatedToken as JwtSecurityToken;

            // Validate nonce
            var nonceClaim = jwt?.Claims.FirstOrDefault(c => c.Type == "nonce")?.Value
                ?? principal.FindFirst("nonce")?.Value;
            if (nonceClaim != expectedNonce)
            {
                _logger.LogWarning("SSO nonce mismatch for {Provider}", provider);
                return null;
            }

            // Validate tid claim against allowed tenant IDs (fail closed when missing or foreign)
            string? tidValue = null;
            var allowedTenantIds = new List<Guid>();
            var isMicrosoft = provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase);
            if (isMicrosoft)
            {
                tidValue = jwt?.Claims.FirstOrDefault(c => c.Type == "tid")?.Value
                    ?? principal.FindFirst("tid")?.Value;
                allowedTenantIds = ParseAllowedTenantIds();

                if (allowedTenantIds.Count > 0)
                {
                    if (string.IsNullOrWhiteSpace(tidValue) ||
                        !Guid.TryParse(tidValue, out var tokenTid) ||
                        !allowedTenantIds.Contains(tokenTid))
                    {
                        _logger.LogWarning("SSO tenant ID {TenantId} missing or not in allowed list for {Provider}",
                            tidValue ?? "<missing>", provider);
                        return null;
                    }

                    // Ensure issuer tenant segment also matches the allowlisted tid when issuer is Microsoft v2
                    var issuerTenantSegment = ExtractMicrosoftIssuerTenantSegment(jwt?.Issuer);
                    if (!string.IsNullOrEmpty(issuerTenantSegment) &&
                        (!Guid.TryParse(issuerTenantSegment, out var issuerTid) || issuerTid != tokenTid))
                    {
                        _logger.LogWarning("SSO issuer tenant {IssuerTenant} does not match token tid {TokenTid}",
                            issuerTenantSegment, tokenTid);
                        return null;
                    }
                }
                else if (DetectSSOMode(provider) == SSOMode.PkcePublicClient)
                {
                    _logger.LogError("PKCE mode requires DirectoryTenantId but none configured");
                    return null;
                }
            }

            // Extract subject and email claims
            var subjectId = jwt?.Claims.FirstOrDefault(c => c.Type == "sub")?.Value
                ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? principal.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(subjectId))
            {
                _logger.LogWarning("SSO ID token has no subject claim for {Provider}", provider);
                return null;
            }

            var email = jwt?.Claims.FirstOrDefault(c => c.Type == "email")?.Value
                ?? principal.FindFirst(ClaimTypes.Email)?.Value
                ?? principal.FindFirst("email")?.Value
                ?? jwt?.Claims.FirstOrDefault(c => c.Type == "preferred_username")?.Value
                ?? principal.FindFirst("preferred_username")?.Value;

            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            {
                _logger.LogWarning("SSO ID token has no valid email claim for {Provider}", provider);
                return null;
            }

            // B4-R9-C3: Fail-closed ID token email verification (ported from McpSSOService B3-R8-C1).
            // Prevents Microsoft Entra /common nOAuth, consumer MSA spoofing, and unverified OIDC takeover.
            var emailVerifiedRaw = jwt?.Claims.FirstOrDefault(c => c.Type == "email_verified")?.Value
                ?? principal.FindFirst("email_verified")?.Value;
            var xmsEdovRaw = jwt?.Claims.FirstOrDefault(c => c.Type == "xms_edov")?.Value
                ?? principal.FindFirst("xms_edov")?.Value;
            var tokenIssuer = jwt?.Issuer ?? principal.FindFirst("iss")?.Value;

            var hasEmailVerifiedClaim = !string.IsNullOrWhiteSpace(emailVerifiedRaw);
            var isEmailVerifiedTrue = bool.TryParse(emailVerifiedRaw, out var parsedEmailVerified) && parsedEmailVerified;
            var isEmailVerifiedExplicitFalse = hasEmailVerifiedClaim && !isEmailVerifiedTrue;

            var hasXmsEdovClaim = !string.IsNullOrWhiteSpace(xmsEdovRaw);
            var isXmsEdovTrue = string.Equals(xmsEdovRaw, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(xmsEdovRaw, "true", StringComparison.OrdinalIgnoreCase);
            var isXmsEdovExplicitFalse = hasXmsEdovClaim && !isXmsEdovTrue;

            // Explicit false/0 on either claim ALWAYS fails closed (including pinned enterprise tenants).
            if (isEmailVerifiedExplicitFalse || isXmsEdovExplicitFalse)
            {
                _logger.LogWarning("SSO rejected unverified email token for {Provider}: explicit unverified claim", provider);
                return null;
            }

            bool isEmailVerified;
            if (isMicrosoft)
            {
                var isConsumerMsa = string.Equals(tidValue, MicrosoftConsumerTenantId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(tokenIssuer)
                        && tokenIssuer.Contains(MicrosoftConsumerTenantId, StringComparison.OrdinalIgnoreCase));

                if (isConsumerMsa && !isXmsEdovTrue)
                {
                    _logger.LogWarning("SSO rejected consumer Microsoft MSA token without xms_edov=1");
                    return null;
                }

                // Microsoft Entra: require xms_edov == 1|true (domain owner verified),
                // or explicit email_verified == true on a non-consumer Entra tenant issuer.
                isEmailVerified = isXmsEdovTrue || (isEmailVerifiedTrue && !isConsumerMsa);

                var isPinnedMicrosoftTenant = allowedTenantIds.Count > 0;
                if (!isEmailVerified && !isPinnedMicrosoftTenant)
                {
                    _logger.LogWarning(
                        "SSO rejected unverified Microsoft Entra email token (missing xms_edov=1 / verified enterprise email claim)");
                    return null;
                }
            }
            else
            {
                // Google & generic OIDC providers strictly require email_verified == true.
                isEmailVerified = isEmailVerifiedTrue;
                if (!isEmailVerified)
                {
                    _logger.LogWarning("SSO rejected unverified email token for {Provider}", provider);
                    return null;
                }
            }

            return new ValidatedTokenClaims
            {
                SubjectId = subjectId,
                Email = email,
                DisplayName = principal.FindFirst("name")?.Value,
                GivenName = principal.FindFirst(ClaimTypes.GivenName)?.Value
                    ?? principal.FindFirst("given_name")?.Value,
                FamilyName = principal.FindFirst(ClaimTypes.Surname)?.Value
                    ?? principal.FindFirst("family_name")?.Value,
                TenantId = tidValue,
                EmailVerified = isEmailVerified,
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SSO ID token validation failed for {Provider}", provider);
            return null;
        }
    }

    internal (string? ClientId, string Authority) GetProviderConfig(string provider)
    {
        return provider.ToLowerInvariant() switch
        {
            "microsoft" => (
                _configuration["SSO:Microsoft:ClientId"],
                GetMicrosoftAuthority()
            ),
            "google" => (
                _configuration["SSO:Google:ClientId"],
                "https://accounts.google.com"
            ),
            _ => (null, "")
        };
    }

    internal SSOMode DetectSSOMode(string provider)
    {
        if (!provider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            return SSOMode.Disabled;

        var isEnabled = _configuration.GetValue<bool>("SSO:Enabled");
        if (!isEnabled) return SSOMode.Disabled;

        var clientId = _configuration["SSO:Microsoft:ClientId"];
        if (string.IsNullOrEmpty(clientId)) return SSOMode.Disabled;

        var clientSecret = _configuration["SSO:Microsoft:ClientSecret"];
        if (!string.IsNullOrEmpty(clientSecret))
            return SSOMode.ConfidentialClient;

        var tenantIds = ParseAllowedTenantIds();
        if (tenantIds.Count > 0)
            return SSOMode.PkcePublicClient;

        return SSOMode.Disabled;
    }

    internal List<Guid> ParseAllowedTenantIds()
    {
        var raw = _configuration["SSO:Microsoft:DirectoryTenantId"];
        if (string.IsNullOrWhiteSpace(raw)) return new List<Guid>();

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => Guid.TryParse(s, out _))
            .Select(Guid.Parse)
            .Distinct()
            .ToList();
    }

    private string GetMicrosoftAuthority()
    {
        var tenantIds = ParseAllowedTenantIds();
        if (tenantIds.Count == 1)
            return $"https://login.microsoftonline.com/{tenantIds[0]}/v2.0";
        return "https://login.microsoftonline.com/common/v2.0";
    }

    internal string? GetClientSecret(string provider)
    {
        return provider.ToLowerInvariant() switch
        {
            "microsoft" => _configuration["SSO:Microsoft:ClientSecret"],
            "google" => _configuration["SSO:Google:ClientSecret"],
            _ => null
        };
    }

    private async Task<OpenIdConnectConfiguration> GetOidcConfigurationAsync(string authority)
    {
        var metadataAddress = $"{authority.TrimEnd('/')}/.well-known/openid-configuration";

        if (OidcConfigCache.TryGetValue(metadataAddress, out var cached) &&
            cached.FetchedAt > DateTime.UtcNow.AddMinutes(-OidcCacheMinutes))
        {
            return cached.Config;
        }

        var configManager = new ConfigurationManager<OpenIdConnectConfiguration>(
            metadataAddress,
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(_httpClientFactory.CreateClient()));

        var config = await configManager.GetConfigurationAsync();
        OidcConfigCache[metadataAddress] = (config, DateTime.UtcNow);

        return config;
    }

    private Task<bool> IsTenantActiveAsync(Guid tenantId) =>
        _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && t.IsActive);

    private static string? ExtractMicrosoftIssuerTenantSegment(string? issuer)
    {
        if (string.IsNullOrWhiteSpace(issuer) ||
            !Uri.TryCreate(issuer, UriKind.Absolute, out var uri) ||
            !uri.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 && segments[^1].Equals("v2.0", StringComparison.OrdinalIgnoreCase)
            ? segments[0]
            : null;
    }

    private string GenerateJwtToken(User user, DateTime expiresAt) =>
        JwtTokenHelper.GenerateToken(user, expiresAt, _options.JwtSecret, _options.JwtIssuer, _logger);

    internal static string GenerateCodeVerifier()
    {
        var bytes = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    internal static string GenerateCodeChallenge(string codeVerifier)
    {
        using var sha256 = SHA256.Create();
        var bytes = sha256.ComputeHash(Encoding.ASCII.GetBytes(codeVerifier));
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    internal static string GenerateSecureRandomString(int length)
    {
        var bytes = new byte[length];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_')[..length];
    }

    internal static void CleanupExpiredStates()
    {
        var expired = StateStore
            .Where(kvp => kvp.Value.ExpiresAt < DateTime.UtcNow)
            .Select(kvp => kvp.Key).ToList();
        foreach (var key in expired)
            StateStore.TryRemove(key, out _);
    }

    /// <summary>
    /// Clears the static state store. Used for testing.
    /// </summary>
    internal static void ClearStateStore()
    {
        StateStore.Clear();
    }

    /// <summary>
    /// Clears the OIDC configuration cache. Used for testing.
    /// </summary>
    internal static void ClearOidcCache()
    {
        OidcConfigCache.Clear();
    }

    internal class TokenResponse
    {
        [JsonPropertyName("id_token")]
        public string? IdToken { get; set; }

        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }

        [JsonPropertyName("expires_in")]
        public int? ExpiresIn { get; set; }
    }
}

public class SSOStateData
{
    public string Provider { get; set; } = string.Empty;
    public string RedirectUri { get; set; } = string.Empty;
    public string CodeVerifier { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public class ValidatedTokenClaims
{
    public string SubjectId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? GivenName { get; set; }
    public string? FamilyName { get; set; }
    public string? TenantId { get; set; }
    public bool? EmailVerified { get; set; }
}

public enum SSOMode
{
    Disabled,
    PkcePublicClient,
    ConfidentialClient
}
