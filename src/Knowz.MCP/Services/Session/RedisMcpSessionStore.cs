using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;

namespace Knowz.MCP.Services.Session;

/// <summary>
/// Redis-backed implementation of IMcpSessionStore that persists sessions across deployments and restarts.
/// Falls back to in-memory storage if Redis is unavailable.
/// </summary>
public class RedisMcpSessionStore : IMcpSessionStore
{
    private readonly IDistributedCache _cache;
    private readonly ILogger<RedisMcpSessionStore> _logger;
    private readonly TimeSpan _sessionTimeout;
    private readonly ConcurrentDictionary<string, SessionData> _fallbackStore = new();
    private readonly ConcurrentDictionary<string, SessionData> _fallbackOpaqueTokens = new();
    private bool _redisAvailable = true;
    private readonly bool _failClosed;

    private const string KeyPrefix = "session:";
    internal const string OpaqueTokenKeyPrefix = "oauth-token:";

    public RedisMcpSessionStore(IDistributedCache cache, ILogger<RedisMcpSessionStore> logger, IConfiguration configuration)
    {
        _cache = cache;
        _logger = logger;
        _failClosed = SessionStoreFailure.IsFailClosed(cache);

        var timeoutHours = configuration.GetValue<int>("MCP_SESSION_TIMEOUT_HOURS", 720); // 30 days default
        _sessionTimeout = TimeSpan.FromHours(timeoutHours);

        _logger.LogInformation("MCP session store initialized with {TimeoutHours}h timeout", timeoutHours);
    }

    public TimeSpan SessionTimeout => _sessionTimeout;

    public void StoreApiKey(string sessionId, string apiKey) =>
        StoreSession(sessionId, apiKey, sandboxVaultId: null);

    public void StoreSession(string sessionId, string apiKey, string? sandboxVaultId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(apiKey))
            return;

        var data = new SessionData
        {
            ApiKey = apiKey,
            OwnerHash = SseStreamOwner.For(apiKey),
            SandboxVaultId = NormalizeSandbox(sandboxVaultId),
            Kind = McpSessionEntryKind.McpTransportSession,
            LastActivity = DateTime.UtcNow
        };

        try
        {
            var json = JsonSerializer.Serialize(data);
            var options = new DistributedCacheEntryOptions
            {
                SlidingExpiration = _sessionTimeout
            };

            _cache.SetString(KeyPrefix + sessionId, json, options);
            _redisAvailable = true;

            _logger.LogDebug("Stored API key for MCP session in Redis");
        }
        catch (Exception ex)
        {
            _redisAvailable = false;
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "session.store", _logger);
            _logger.LogWarning(ex, "Redis unavailable, falling back to in-memory for MCP session");

            _fallbackStore.AddOrUpdate(
                sessionId,
                _ => data,
                (_, _) => data);
        }
    }

    public string? GetApiKey(string sessionId) =>
        GetSession(sessionId)?.ApiKey;

    public McpSessionEntry? GetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        try
        {
            // Redis SlidingExpiration auto-extends TTL on each Get — no manual re-write needed
            var json = _cache.GetString(KeyPrefix + sessionId);
            if (json != null)
            {
                var data = JsonSerializer.Deserialize<SessionData>(json);
                _redisAvailable = true;
                return ToSessionEntry(data);
            }
        }
        catch (Exception ex)
        {
            _redisAvailable = false;
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "session.get", _logger);
            _logger.LogWarning(ex, "Redis unavailable during GetSession for MCP session, checking fallback");
        }

        if (_fallbackStore.TryGetValue(sessionId, out var fallbackData))
        {
            fallbackData.LastActivity = DateTime.UtcNow;
            return ToSessionEntry(fallbackData);
        }

        return null;
    }

    public void StoreOpaqueAccessToken(string accessToken, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(apiKey))
            return;

        var data = new SessionData
        {
            ApiKey = apiKey,
            OwnerHash = SseStreamOwner.For(apiKey),
            SandboxVaultId = null,
            Kind = McpSessionEntryKind.OAuthOpaqueToken,
            LastActivity = DateTime.UtcNow
        };

        try
        {
            var json = JsonSerializer.Serialize(data);
            var options = new DistributedCacheEntryOptions
            {
                SlidingExpiration = _sessionTimeout
            };

            _cache.SetString(OpaqueTokenKeyPrefix + accessToken, json, options);
            _redisAvailable = true;

            _logger.LogDebug("Stored opaque OAuth access token in Redis");
        }
        catch (Exception ex)
        {
            _redisAvailable = false;
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth_token.store", _logger);
            _logger.LogWarning(ex, "Redis unavailable, falling back to in-memory for opaque OAuth access token");

            _fallbackOpaqueTokens.AddOrUpdate(
                accessToken,
                _ => data,
                (_, _) => data);
        }
    }

    public string? GetOpaqueAccessTokenApiKey(string accessToken) =>
        GetOpaqueAccessToken(accessToken)?.ApiKey;

    public McpSessionEntry? GetOpaqueAccessToken(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return null;

        try
        {
            var json = _cache.GetString(OpaqueTokenKeyPrefix + accessToken);
            if (json != null)
            {
                var data = JsonSerializer.Deserialize<SessionData>(json);
                _redisAvailable = true;
                return ToOpaqueTokenEntry(data);
            }
        }
        catch (Exception ex)
        {
            _redisAvailable = false;
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth_token.get", _logger);
            _logger.LogWarning(ex, "Redis unavailable during GetOpaqueAccessToken, checking fallback");
        }

        if (_fallbackOpaqueTokens.TryGetValue(accessToken, out var fallbackData))
        {
            fallbackData.LastActivity = DateTime.UtcNow;
            return ToOpaqueTokenEntry(fallbackData);
        }

        return null;
    }

    public void RemoveOpaqueAccessToken(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return;

        try
        {
            _cache.Remove(OpaqueTokenKeyPrefix + accessToken);
            _logger.LogDebug("Removed opaque OAuth access token from Redis");
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "oauth_token.remove", _logger);
            _logger.LogWarning(ex, "Redis unavailable during RemoveOpaqueAccessToken");
        }

        _fallbackOpaqueTokens.TryRemove(accessToken, out _);
    }

    private static McpSessionEntry? ToSessionEntry(SessionData? data)
    {
        if (data is null
            || string.IsNullOrWhiteSpace(data.ApiKey)
            || data.Kind != McpSessionEntryKind.McpTransportSession)
            return null;

        var ownerHash = string.IsNullOrWhiteSpace(data.OwnerHash)
            ? SseStreamOwner.For(data.ApiKey)
            : data.OwnerHash;
        return new McpSessionEntry(
            data.ApiKey,
            ownerHash,
            NormalizeSandbox(data.SandboxVaultId),
            McpSessionEntryKind.McpTransportSession);
    }

    private static McpSessionEntry? ToOpaqueTokenEntry(SessionData? data)
    {
        if (data is null
            || string.IsNullOrWhiteSpace(data.ApiKey)
            || data.Kind != McpSessionEntryKind.OAuthOpaqueToken
            || !string.IsNullOrWhiteSpace(data.SandboxVaultId))
            return null;

        var ownerHash = string.IsNullOrWhiteSpace(data.OwnerHash)
            ? SseStreamOwner.For(data.ApiKey)
            : data.OwnerHash;
        return new McpSessionEntry(
            data.ApiKey,
            ownerHash,
            SandboxVaultId: null,
            Kind: McpSessionEntryKind.OAuthOpaqueToken);
    }

    private static string? NormalizeSandbox(string? sandboxVaultId) =>
        string.IsNullOrWhiteSpace(sandboxVaultId) ? null : sandboxVaultId.Trim();

    public void RemoveSession(string sessionId)
    {
        try
        {
            _cache.Remove(KeyPrefix + sessionId);
            _logger.LogDebug("Removed MCP session from Redis");
        }
        catch (Exception ex)
        {
            SessionStoreFailure.ThrowIfFailClosed(_failClosed, ex, "session.remove", _logger);
            _logger.LogWarning(ex, "Redis unavailable during RemoveSession for MCP session");
        }

        _fallbackStore.TryRemove(sessionId, out _);
    }

    public void CleanupExpiredSessions()
    {
        var cutoff = DateTime.UtcNow - _sessionTimeout;
        var expiredSessions = _fallbackStore
            .Where(kvp => kvp.Value.LastActivity < cutoff)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var sessionId in expiredSessions)
        {
            _fallbackStore.TryRemove(sessionId, out _);
        }

        var expiredTokens = _fallbackOpaqueTokens
            .Where(kvp => kvp.Value.LastActivity < cutoff)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var accessToken in expiredTokens)
        {
            _fallbackOpaqueTokens.TryRemove(accessToken, out _);
        }

        if (expiredSessions.Count > 0 || expiredTokens.Count > 0)
        {
            _logger.LogInformation(
                "Cleaned up {SessionCount} expired in-memory fallback sessions and {TokenCount} expired opaque OAuth tokens",
                expiredSessions.Count,
                expiredTokens.Count);
        }
    }

    public bool IsRedisAvailable => _redisAvailable;

    public int FallbackSessionCount => _fallbackStore.Count;

    private class SessionData
    {
        public string? ApiKey { get; set; }
        public string? OwnerHash { get; set; }
        public string? SandboxVaultId { get; set; }
        public McpSessionEntryKind Kind { get; set; } = McpSessionEntryKind.McpTransportSession;
        public DateTime LastActivity { get; set; }
    }

}
