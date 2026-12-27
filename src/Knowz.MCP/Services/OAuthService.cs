using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Knowz.MCP.Services.Session;
using Microsoft.Extensions.Caching.Distributed;

namespace Knowz.MCP.Services;

public interface IOAuthService
{
    AuthorizationRequest CreateAuthorizationRequest(
        string clientId,
        string redirectUri,
        string scope,
        string state,
        string codeChallenge,
        string codeChallengeMethod);

    AuthorizationRequest? GetAuthorizationRequest(string requestId);

    /// <param name="claims">
    /// OIDC claims for the user who just authenticated, when the login path knows them.
    /// Carried onto the authorization code, the access token and every rotated refresh token.
    /// </param>
    string CompleteAuthorization(string requestId, string apiKey, OidcUserClaims? claims = null);

    TokenResult? ExchangeCode(string code, string codeVerifier, string redirectUri);

    void CleanupExpired();

    /// <summary>
    /// Creates a refresh token mapped to the given API key and scope.
    /// Stored in Redis with 30-day TTL.
    /// </summary>
    string CreateRefreshToken(string apiKey, string scope, OidcUserClaims? claims = null);

    /// <summary>
    /// Exchanges a refresh token for a new access token and rotated refresh token.
    /// The old refresh token is invalidated. Returns null if token is invalid or expired.
    /// </summary>
    TokenResult? ExchangeRefreshToken(string refreshToken);

    /// <summary>
    /// Mints an opaque, revocable access token mapped to the given API key in the
    /// MCP session store. Every OAuth grant returns one of these instead of the raw
    /// API key; McpAuthMiddleware resolves it back on subsequent requests.
    /// </summary>
    string IssueOpaqueAccessToken(string apiKey, OidcUserClaims? claims = null);

    /// <summary>
    /// Real lifetime (seconds) of opaque access tokens — the session store's
    /// sliding timeout. Reported as expires_in on token responses.
    /// </summary>
    int AccessTokenExpirySeconds { get; }

    /// <summary>
    /// Returns the OIDC claims stored against an opaque access token, or null when the token
    /// is unknown/revoked or was issued without claims. Served by GET /oauth/userinfo.
    /// </summary>
    OidcUserClaims? TryGetUserInfo(string accessToken);

    /// <summary>
    /// Attaches claims to an already-issued access token (userinfo's best-effort fill for
    /// tokens minted without claims). No-op when the token no longer resolves.
    /// </summary>
    void StoreUserInfo(string accessToken, OidcUserClaims claims);
}

public class OAuthService : IOAuthService
{
    /// <summary>
    /// Default token expiry (30 days) — matches the session store's default sliding
    /// timeout, so it is the real lifetime of an idle opaque access token. Prefer
    /// <see cref="AccessTokenExpirySeconds"/>, which tracks the configured timeout.
    /// </summary>
    public const int TokenExpirySeconds = 2592000;

    /// <summary>
    /// Session cookie lifetime. Derived from TokenExpirySeconds to stay in sync.
    /// Used by Program.cs (initial cookie) and McpAuthMiddleware (sliding refresh).
    /// </summary>
    public static readonly TimeSpan SessionCookieMaxAge = TimeSpan.FromSeconds(TokenExpirySeconds);

    private readonly IDistributedCache _cache;
    private readonly IMcpSessionStore _sessionStore;
    private readonly ILogger<OAuthService> _logger;
    private readonly bool _failClosed;

    private readonly ConcurrentDictionary<string, AuthorizationRequest> _fallbackRequests = new();
    private readonly ConcurrentDictionary<string, AuthorizationCode> _fallbackCodes = new();
    private readonly ConcurrentDictionary<string, RefreshTokenData> _fallbackRefreshTokens = new();
    private readonly ConcurrentDictionary<string, StoredUserInfo> _fallbackUserInfo = new();

    private const string PendingRequestPrefix = "oauth:req:";
    private const string AuthCodePrefix = "oauth:code:";
    private const string RefreshTokenPrefix = "oauth:refresh:";
    private const string UserInfoPrefix = "oauth:userinfo:";
    private static readonly TimeSpan RefreshTokenTtl = TimeSpan.FromDays(90);

    /// <summary>How long a rotated refresh token still yields its replacement (lost response / concurrent refresh).</summary>
    internal static readonly TimeSpan RefreshReuseGrace = TimeSpan.FromSeconds(120);

    public OAuthService(IDistributedCache cache, IMcpSessionStore sessionStore, ILogger<OAuthService> logger)
    {
        _cache = cache;
        _sessionStore = sessionStore;
        _logger = logger;
        _failClosed = SessionStoreFailure.IsFailClosed(cache);
    }

    public int AccessTokenExpirySeconds => (int)_sessionStore.SessionTimeout.TotalSeconds;

    public string IssueOpaqueAccessToken(string apiKey, OidcUserClaims? claims = null)
    {
        var token = GenerateSecureCode();
        _sessionStore.StoreOpaqueAccessToken(token, apiKey);
        if (claims != null)
            StoreUserInfo(token, claims);
        return token;
    }

    public OidcUserClaims? TryGetUserInfo(string accessToken)
    {
        // The session store is the source of truth for token validity — claims for a
        // revoked or expired token must not outlive it.
        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(_sessionStore.GetOpaqueAccessTokenApiKey(accessToken)))
            return null;

        var key = UserInfoKey(accessToken);

        try
        {
            // GetString refreshes the sliding expiration, keeping claims alive as long as the token.
            var json = _cache.GetString(key);
            if (json != null)
                return JsonSerializer.Deserialize<OidcUserClaims>(json);
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.userinfo.get", _logger);
            _logger.LogWarning(ex, "Redis unavailable during TryGetUserInfo, checking fallback");
        }

        if (_fallbackUserInfo.TryGetValue(key, out var fallback))
        {
            fallback.LastActivity = DateTime.UtcNow;
            return fallback.Claims;
        }

        return null;
    }

    public void StoreUserInfo(string accessToken, OidcUserClaims claims)
    {
        if (string.IsNullOrWhiteSpace(accessToken) ||
            string.IsNullOrWhiteSpace(_sessionStore.GetOpaqueAccessTokenApiKey(accessToken)))
            return;

        var key = UserInfoKey(accessToken);

        try
        {
            _cache.SetString(key, JsonSerializer.Serialize(claims),
                new DistributedCacheEntryOptions
                {
                    SlidingExpiration = _sessionStore.SessionTimeout
                });
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.userinfo.store", _logger);
            _logger.LogWarning(ex, "Redis unavailable, storing userinfo claims in memory");
            _fallbackUserInfo[key] = new StoredUserInfo { Claims = claims, LastActivity = DateTime.UtcNow };
        }
    }

    public AuthorizationRequest CreateAuthorizationRequest(
        string clientId,
        string redirectUri,
        string scope,
        string state,
        string codeChallenge,
        string codeChallengeMethod)
    {
        var request = new AuthorizationRequest
        {
            RequestId = Guid.NewGuid().ToString("N"),
            ClientId = clientId,
            RedirectUri = redirectUri,
            Scope = scope,
            State = state,
            CodeChallenge = codeChallenge,
            CodeChallengeMethod = codeChallengeMethod,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        };

        try
        {
            var json = JsonSerializer.Serialize(request);
            _cache.SetString(PendingRequestPrefix + request.RequestId, json,
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10)
                });
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.authreq.create", _logger);
            _logger.LogWarning(ex, "Redis unavailable, falling back to in-memory for OAuth request {RequestId}", request.RequestId);
            _fallbackRequests[request.RequestId] = request;
        }

        _logger.LogInformation("Created authorization request {RequestId} for client {ClientId}",
            request.RequestId, clientId);
        return request;
    }

    public AuthorizationRequest? GetAuthorizationRequest(string requestId)
    {
        try
        {
            var json = _cache.GetString(PendingRequestPrefix + requestId);
            if (json != null)
            {
                var request = JsonSerializer.Deserialize<AuthorizationRequest>(json);
                if (request != null && request.ExpiresAt > DateTime.UtcNow)
                    return request;
            }
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.authreq.get", _logger);
            _logger.LogWarning(ex, "Redis unavailable during GetAuthorizationRequest, checking fallback");
        }

        // In-memory fallback
        if (_fallbackRequests.TryGetValue(requestId, out var fallback))
        {
            if (fallback.ExpiresAt > DateTime.UtcNow)
                return fallback;
            _fallbackRequests.TryRemove(requestId, out _);
        }

        return null;
    }

    public string CompleteAuthorization(string requestId, string apiKey, OidcUserClaims? claims = null)
    {
        AuthorizationRequest? request = null;

        // Try Redis first
        try
        {
            var json = _cache.GetString(PendingRequestPrefix + requestId);
            if (json != null)
            {
                request = JsonSerializer.Deserialize<AuthorizationRequest>(json);
                _cache.Remove(PendingRequestPrefix + requestId);
            }
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.authreq.complete", _logger);
            _logger.LogWarning(ex, "Redis unavailable during CompleteAuthorization");
        }

        // Fallback to in-memory
        if (request == null)
        {
            if (!_fallbackRequests.TryRemove(requestId, out request))
                throw new InvalidOperationException("Authorization request not found or expired");
        }

        var code = GenerateSecureCode();
        var authCode = new AuthorizationCode
        {
            Code = code,
            ClientId = request.ClientId,
            RedirectUri = request.RedirectUri,
            Scope = request.Scope,
            CodeChallenge = request.CodeChallenge,
            CodeChallengeMethod = request.CodeChallengeMethod,
            ApiKey = apiKey,
            Claims = claims,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        };

        try
        {
            var codeJson = JsonSerializer.Serialize(authCode);
            _cache.SetString(AuthCodePrefix + code, codeJson,
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5)
                });
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.authcode.store", _logger);
            _logger.LogWarning(ex, "Redis unavailable, falling back to in-memory for auth code");
            _fallbackCodes[code] = authCode;
        }

        _logger.LogInformation("Generated authorization code for client {ClientId}", request.ClientId);
        return code;
    }

    public TokenResult? ExchangeCode(string code, string codeVerifier, string redirectUri)
    {
        AuthorizationCode? authCode = null;

        // Try Redis first (get + remove for single-use)
        try
        {
            var json = _cache.GetString(AuthCodePrefix + code);
            if (json != null)
            {
                authCode = JsonSerializer.Deserialize<AuthorizationCode>(json);
                _cache.Remove(AuthCodePrefix + code);
            }
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.authcode.exchange", _logger);
            _logger.LogWarning(ex, "Redis unavailable during ExchangeCode");
        }

        // Fallback to in-memory
        if (authCode == null)
        {
            if (!_fallbackCodes.TryRemove(code, out authCode))
            {
                _logger.LogWarning("Authorization code not found or already used");
                return null;
            }
        }

        if (authCode.ExpiresAt < DateTime.UtcNow)
        {
            _logger.LogWarning("Authorization code expired");
            return null;
        }

        if (authCode.RedirectUri != redirectUri)
        {
            _logger.LogWarning("Redirect URI mismatch");
            return null;
        }

        if (!ValidatePkce(authCode.CodeChallenge, authCode.CodeChallengeMethod, codeVerifier))
        {
            _logger.LogWarning("PKCE validation failed");
            return null;
        }

        _logger.LogInformation("Successfully exchanged authorization code for client {ClientId}",
            authCode.ClientId);

        var refreshToken = CreateRefreshToken(authCode.ApiKey, authCode.Scope, authCode.Claims);

        return new TokenResult
        {
            AccessToken = IssueOpaqueAccessToken(authCode.ApiKey, authCode.Claims),
            TokenType = "Bearer",
            ExpiresIn = AccessTokenExpirySeconds,
            Scope = authCode.Scope,
            RefreshToken = refreshToken
        };
    }

    public string CreateRefreshToken(string apiKey, string scope, OidcUserClaims? claims = null)
    {
        var token = GenerateSecureCode();
        var data = new RefreshTokenData
        {
            ApiKey = apiKey,
            Scope = scope,
            Claims = claims,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(RefreshTokenTtl)
        };

        try
        {
            var json = JsonSerializer.Serialize(data);
            _cache.SetString(RefreshTokenPrefix + token, json,
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = RefreshTokenTtl
                });
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.refresh.create", _logger);
            _logger.LogWarning(ex, "Redis unavailable, storing refresh token in memory");
            _fallbackRefreshTokens[token] = data;
        }

        _logger.LogInformation("Created refresh token for scope {Scope}", scope);
        return token;
    }

    public TokenResult? ExchangeRefreshToken(string refreshToken)
    {
        RefreshTokenData? data = null;
        var fromRedis = false;

        // Read without deleting: the old token is replaced by a short grace record below, not removed,
        // so a refresh whose response was lost (deploy drain, client crash) or two client processes
        // refreshing at once (Claude Code sessions sharing one credential) no longer end in
        // invalid_grant and a forced sign-in (OPS_McpDurableSessions R3).
        try
        {
            var json = _cache.GetString(RefreshTokenPrefix + refreshToken);
            if (json != null)
            {
                data = JsonSerializer.Deserialize<RefreshTokenData>(json);
                fromRedis = data != null;
            }
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.refresh.exchange", _logger);
            _logger.LogWarning(ex, "Redis unavailable during ExchangeRefreshToken");
        }

        // Fallback to in-memory (only reachable when no Redis is configured)
        if (data == null)
        {
            if (!_fallbackRefreshTokens.TryRemove(refreshToken, out data))
            {
                _logger.LogWarning("Refresh token not found or already used");
                return null;
            }
        }

        if (data.ExpiresAt < DateTime.UtcNow)
        {
            _logger.LogWarning("Refresh token expired");
            return null;
        }

        // Replay inside the grace window: hand back the replacement issued moments ago (still a single
        // live refresh chain) with a fresh access token for the same key.
        if (!string.IsNullOrEmpty(data.ReplacedBy))
        {
            if (data.RotatedAt is { } rotatedAt && DateTime.UtcNow - rotatedAt <= RefreshReuseGrace)
            {
                _logger.LogInformation("Refresh token replayed within the {GraceSeconds}s rotation grace window; returning its replacement",
                    (int)RefreshReuseGrace.TotalSeconds);
                return new TokenResult
                {
                    AccessToken = IssueOpaqueAccessToken(data.ApiKey, data.Claims),
                    TokenType = "Bearer",
                    ExpiresIn = AccessTokenExpirySeconds,
                    Scope = data.Scope,
                    RefreshToken = data.ReplacedBy
                };
            }

            _logger.LogWarning("Rotated refresh token reused after the grace window");
            return null;
        }

        // Rotate: create a new refresh token
        var newRefreshToken = CreateRefreshToken(data.ApiKey, data.Scope, data.Claims);

        if (fromRedis)
        {
            try
            {
                var graceRecord = new RefreshTokenData
                {
                    ApiKey = data.ApiKey,
                    Scope = data.Scope,
                    Claims = data.Claims,
                    CreatedAt = data.CreatedAt,
                    ExpiresAt = data.ExpiresAt,
                    ReplacedBy = newRefreshToken,
                    RotatedAt = DateTime.UtcNow
                };
                _cache.SetString(RefreshTokenPrefix + refreshToken, JsonSerializer.Serialize(graceRecord),
                    new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = RefreshReuseGrace });
            }
            catch (Exception ex)
            {
                SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth.refresh.rotate", _logger);
            }
        }

        _logger.LogInformation("Successfully refreshed token");

        return new TokenResult
        {
            AccessToken = IssueOpaqueAccessToken(data.ApiKey, data.Claims),
            TokenType = "Bearer",
            ExpiresIn = AccessTokenExpirySeconds,
            Scope = data.Scope,
            RefreshToken = newRefreshToken
        };
    }

    public void CleanupExpired()
    {
        // Redis TTL handles expiration natively — only clean in-memory fallback
        var now = DateTime.UtcNow;

        foreach (var kvp in _fallbackRequests)
        {
            if (kvp.Value.ExpiresAt < now)
                _fallbackRequests.TryRemove(kvp.Key, out _);
        }

        foreach (var kvp in _fallbackCodes)
        {
            if (kvp.Value.ExpiresAt < now)
                _fallbackCodes.TryRemove(kvp.Key, out _);
        }

        foreach (var kvp in _fallbackRefreshTokens)
        {
            if (kvp.Value.ExpiresAt < now)
                _fallbackRefreshTokens.TryRemove(kvp.Key, out _);
        }

        // Same sliding window as the session store entry the claims belong to.
        var userInfoCutoff = now - _sessionStore.SessionTimeout;
        foreach (var kvp in _fallbackUserInfo)
        {
            if (kvp.Value.LastActivity < userInfoCutoff)
                _fallbackUserInfo.TryRemove(kvp.Key, out _);
        }
    }

    /// <summary>
    /// Claims are keyed by a hash of the bearer credential so no token (or raw API key
    /// presented as a Bearer) ever appears in a Redis key name.
    /// </summary>
    private static string UserInfoKey(string accessToken) =>
        UserInfoPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accessToken))).ToLowerInvariant();

    private sealed class StoredUserInfo
    {
        public required OidcUserClaims Claims { get; init; }
        public DateTime LastActivity { get; set; }
    }

    private static string GenerateSecureCode()
    {
        var bytes = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .Replace("=", "");
    }

    private static bool ValidatePkce(string codeChallenge, string method, string codeVerifier)
    {
        if (string.IsNullOrEmpty(codeVerifier))
            return false;

        if (method != "S256")
            return false;

        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.ASCII.GetBytes(codeVerifier));
        var computed = Convert.ToBase64String(hash)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
        return computed == codeChallenge;
    }
}

public class AuthorizationRequest
{
    public required string RequestId { get; init; }
    public required string ClientId { get; init; }
    public required string RedirectUri { get; init; }
    public required string Scope { get; init; }
    public required string State { get; init; }
    public required string CodeChallenge { get; init; }
    public required string CodeChallengeMethod { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }
}

public class AuthorizationCode
{
    public required string Code { get; init; }
    public required string ClientId { get; init; }
    public required string RedirectUri { get; init; }
    public required string Scope { get; init; }
    public required string CodeChallenge { get; init; }
    public required string CodeChallengeMethod { get; init; }
    public required string ApiKey { get; init; }
    public OidcUserClaims? Claims { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }
}

public class RefreshTokenData
{
    public required string ApiKey { get; init; }
    public required string Scope { get; init; }

    /// <summary>Optional so refresh tokens issued before OIDC claims existed still deserialize.</summary>
    public OidcUserClaims? Claims { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }

    /// <summary>Set on the grace record left behind after rotation: the refresh token that replaced this one.</summary>
    public string? ReplacedBy { get; init; }

    /// <summary>When this token was rotated (grace window start).</summary>
    public DateTime? RotatedAt { get; init; }
}

public class TokenResult
{
    public required string AccessToken { get; init; }
    public required string TokenType { get; init; }
    public required int ExpiresIn { get; init; }
    public required string Scope { get; init; }
    public string? RefreshToken { get; init; }
    public int? RefreshExpiresIn { get; init; }
}

/// <summary>
/// OIDC standard claims returned by GET /oauth/userinfo. Captured at login and carried on the
/// authorization code, access token and refresh token (access tokens are opaque — there is no
/// ID token to carry them).
/// </summary>
public class OidcUserClaims
{
    /// <summary>Stable, non-PII subject: the Knowz user id when known, else <see cref="SubjectFromApiKey"/>.</summary>
    public required string Sub { get; init; }
    public string? Email { get; init; }
    public bool EmailVerified { get; init; }

    /// <summary>Absent on claims cached before account-only email assertions were enforced.</summary>
    public bool IdentityEvidenceChecked { get; init; }

    /// <summary>
    /// Stable subject for logins that do not reveal a user id (API key login). Derived from,
    /// but not reversible to, the API key — the raw key must never be used as a subject.
    /// </summary>
    public static string SubjectFromApiKey(string apiKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("knowz-mcp|" + apiKey)))[..32].ToLowerInvariant();
}
