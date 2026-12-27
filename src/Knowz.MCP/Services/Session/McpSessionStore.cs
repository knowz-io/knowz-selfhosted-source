using System.Collections.Concurrent;

namespace Knowz.MCP.Services.Session;

/// <summary>
/// Distinguishes MCP transport sessions from opaque OAuth access tokens so transport
/// session IDs can never be replayed as Bearer/X-Api-Key credentials (and vice versa).
/// </summary>
public enum McpSessionEntryKind
{
    McpTransportSession = 0,
    OAuthOpaqueToken = 1
}

/// <summary>
/// Immutable security metadata stored alongside an MCP session's API key.
/// </summary>
public sealed record McpSessionEntry(
    string ApiKey,
    string OwnerHash,
    string? SandboxVaultId,
    McpSessionEntryKind Kind = McpSessionEntryKind.McpTransportSession);

/// <summary>
/// Thread-safe storage for MCP session data, persisting across HTTP requests within a session.
/// </summary>
public interface IMcpSessionStore
{
    void StoreApiKey(string sessionId, string apiKey);
    string? GetApiKey(string sessionId);

    /// <summary>
    /// Stores the session API key alongside its credential owner hash and immutable sandbox vault binding.
    /// </summary>
    void StoreSession(string sessionId, string apiKey, string? sandboxVaultId) =>
        StoreApiKey(sessionId, apiKey);

    /// <summary>
    /// Retrieves the full session entry (API key, owner hash, and bound sandbox vault).
    /// </summary>
    McpSessionEntry? GetSession(string sessionId)
    {
        var apiKey = GetApiKey(sessionId);
        return string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new McpSessionEntry(apiKey, SseStreamOwner.For(apiKey), null, McpSessionEntryKind.McpTransportSession);
    }

    /// <summary>
    /// Stores an opaque OAuth access token in a keyspace strictly separate from MCP transport sessions.
    /// </summary>
    void StoreOpaqueAccessToken(string accessToken, string apiKey);

    /// <summary>
    /// Retrieves the API key bound to an opaque OAuth access token. Never reads MCP transport sessions
    /// and fails closed if any resolved entry carries a non-null SandboxVaultId or wrong entry kind.
    /// </summary>
    string? GetOpaqueAccessTokenApiKey(string accessToken);

    /// <summary>
    /// Retrieves the full entry for an opaque OAuth access token (strictly OAuthOpaqueToken kind, no sandbox binding).
    /// </summary>
    McpSessionEntry? GetOpaqueAccessToken(string accessToken)
    {
        var apiKey = GetOpaqueAccessTokenApiKey(accessToken);
        return string.IsNullOrWhiteSpace(apiKey)
            ? null
            : new McpSessionEntry(apiKey, SseStreamOwner.For(apiKey), null, McpSessionEntryKind.OAuthOpaqueToken);
    }

    /// <summary>
    /// Revokes an opaque OAuth access token.
    /// </summary>
    void RemoveOpaqueAccessToken(string accessToken);

    void RemoveSession(string sessionId);
    void CleanupExpiredSessions();

    /// <summary>
    /// Sliding inactivity timeout after which stored entries (sessions and opaque
    /// OAuth access tokens) expire. Reported to OAuth clients as expires_in.
    /// </summary>
    TimeSpan SessionTimeout { get; }
}

public class McpSessionStore : IMcpSessionStore
{
    private readonly ConcurrentDictionary<string, SessionData> _sessions = new();
    private readonly ConcurrentDictionary<string, SessionData> _opaqueAccessTokens = new();
    private readonly TimeSpan _sessionTimeout = TimeSpan.FromDays(30);
    private readonly ILogger<McpSessionStore> _logger;

    public McpSessionStore(ILogger<McpSessionStore> logger)
    {
        _logger = logger;
    }

    public TimeSpan SessionTimeout => _sessionTimeout;

    public void StoreApiKey(string sessionId, string apiKey) =>
        StoreSession(sessionId, apiKey, sandboxVaultId: null);

    public void StoreSession(string sessionId, string apiKey, string? sandboxVaultId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(apiKey))
            return;

        var normalizedSandbox = NormalizeSandbox(sandboxVaultId);
        var ownerHash = SseStreamOwner.For(apiKey);

        _sessions.AddOrUpdate(
            sessionId,
            _ => new SessionData
            {
                ApiKey = apiKey,
                OwnerHash = ownerHash,
                SandboxVaultId = normalizedSandbox,
                Kind = McpSessionEntryKind.McpTransportSession,
                LastActivity = DateTime.UtcNow
            },
            (_, existing) =>
            {
                existing.ApiKey = apiKey;
                existing.OwnerHash = ownerHash;
                existing.Kind = McpSessionEntryKind.McpTransportSession;
                // Immutable sandbox binding: never drop a previously bound sandbox vault on refresh.
                existing.SandboxVaultId ??= normalizedSandbox;
                existing.LastActivity = DateTime.UtcNow;
                return existing;
            });

        _logger.LogDebug("Stored API key for MCP session");
    }

    public string? GetApiKey(string sessionId) =>
        GetSession(sessionId)?.ApiKey;

    public McpSessionEntry? GetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        if (_sessions.TryGetValue(sessionId, out var data)
            && !string.IsNullOrWhiteSpace(data.ApiKey)
            && data.Kind == McpSessionEntryKind.McpTransportSession)
        {
            data.LastActivity = DateTime.UtcNow;
            var ownerHash = string.IsNullOrWhiteSpace(data.OwnerHash)
                ? SseStreamOwner.For(data.ApiKey)
                : data.OwnerHash;
            return new McpSessionEntry(
                data.ApiKey,
                ownerHash,
                NormalizeSandbox(data.SandboxVaultId),
                McpSessionEntryKind.McpTransportSession);
        }

        return null;
    }

    public void StoreOpaqueAccessToken(string accessToken, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(apiKey))
            return;

        var ownerHash = SseStreamOwner.For(apiKey);

        _opaqueAccessTokens.AddOrUpdate(
            accessToken,
            _ => new SessionData
            {
                ApiKey = apiKey,
                OwnerHash = ownerHash,
                SandboxVaultId = null,
                Kind = McpSessionEntryKind.OAuthOpaqueToken,
                LastActivity = DateTime.UtcNow
            },
            (_, existing) =>
            {
                existing.ApiKey = apiKey;
                existing.OwnerHash = ownerHash;
                existing.SandboxVaultId = null;
                existing.Kind = McpSessionEntryKind.OAuthOpaqueToken;
                existing.LastActivity = DateTime.UtcNow;
                return existing;
            });

        _logger.LogDebug("Stored opaque OAuth access token");
    }

    public string? GetOpaqueAccessTokenApiKey(string accessToken) =>
        GetOpaqueAccessToken(accessToken)?.ApiKey;

    public McpSessionEntry? GetOpaqueAccessToken(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return null;

        if (_opaqueAccessTokens.TryGetValue(accessToken, out var data)
            && !string.IsNullOrWhiteSpace(data.ApiKey)
            && data.Kind == McpSessionEntryKind.OAuthOpaqueToken
            && string.IsNullOrWhiteSpace(data.SandboxVaultId))
        {
            data.LastActivity = DateTime.UtcNow;
            var ownerHash = string.IsNullOrWhiteSpace(data.OwnerHash)
                ? SseStreamOwner.For(data.ApiKey)
                : data.OwnerHash;
            return new McpSessionEntry(
                data.ApiKey,
                ownerHash,
                SandboxVaultId: null,
                Kind: McpSessionEntryKind.OAuthOpaqueToken);
        }

        return null;
    }

    public void RemoveOpaqueAccessToken(string accessToken)
    {
        if (!string.IsNullOrWhiteSpace(accessToken) && _opaqueAccessTokens.TryRemove(accessToken, out _))
        {
            _logger.LogDebug("Removed opaque OAuth access token");
        }
    }

    private static string? NormalizeSandbox(string? sandboxVaultId) =>
        string.IsNullOrWhiteSpace(sandboxVaultId) ? null : sandboxVaultId.Trim();

    public void RemoveSession(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out _))
        {
            _logger.LogDebug("Removed MCP session");
        }
    }

    public void CleanupExpiredSessions()
    {
        var cutoff = DateTime.UtcNow - _sessionTimeout;
        var expiredSessions = _sessions
            .Where(kvp => kvp.Value.LastActivity < cutoff)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var sessionId in expiredSessions)
        {
            RemoveSession(sessionId);
        }

        var expiredTokens = _opaqueAccessTokens
            .Where(kvp => kvp.Value.LastActivity < cutoff)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var accessToken in expiredTokens)
        {
            RemoveOpaqueAccessToken(accessToken);
        }

        if (expiredSessions.Count > 0 || expiredTokens.Count > 0)
        {
            _logger.LogInformation(
                "Cleaned up {SessionCount} expired MCP sessions and {TokenCount} expired opaque OAuth tokens",
                expiredSessions.Count,
                expiredTokens.Count);
        }
    }

    private class SessionData
    {
        public string? ApiKey { get; set; }
        public string? OwnerHash { get; set; }
        public string? SandboxVaultId { get; set; }
        public McpSessionEntryKind Kind { get; set; } = McpSessionEntryKind.McpTransportSession;
        public DateTime LastActivity { get; set; }
    }
}
