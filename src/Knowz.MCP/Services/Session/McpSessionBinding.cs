namespace Knowz.MCP.Services.Session;

/// <summary>
/// Binds an MCP session id to an API key without ever re-binding a session that already belongs to a
/// different key. A caller who presents someone else's session id with their own key gets a fresh id
/// instead; otherwise the victim's next session-only request would run as the caller.
/// </summary>
public static class McpSessionBinding
{
    /// <returns>
    /// The session id to use: <paramref name="sessionId"/> when it was unbound or already bound to
    /// <paramref name="apiKey"/>; a fresh id (bound to <paramref name="apiKey"/>) when it belongs to another
    /// key; null when no session id was given.
    /// </returns>
    public static string? BindOrRotate(IMcpSessionStore store, string? sessionId, string apiKey) =>
        BindOrRotate(store, sessionId, apiKey, sandboxVaultId: null);

    /// <summary>
    /// Binds <paramref name="sessionId"/> to <paramref name="apiKey"/> and its immutable
    /// <paramref name="sandboxVaultId"/>, rotating to a fresh session ID when already bound
    /// to a different credential owner and never clearing an existing bound sandbox vault.
    /// </summary>
    public static string? BindOrRotate(
        IMcpSessionStore store,
        string? sessionId,
        string apiKey,
        string? sandboxVaultId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        var normalizedSandbox = string.IsNullOrWhiteSpace(sandboxVaultId) ? null : sandboxVaultId.Trim();
        var existing = ReadSession(store, sessionId);
        if (existing != null)
        {
            var callerOwner = SseStreamOwner.For(apiKey);
            if (!SseStreamOwner.Matches(existing.OwnerHash, callerOwner)
                || !string.Equals(existing.ApiKey, apiKey, StringComparison.Ordinal))
            {
                var fresh = Guid.NewGuid().ToString();
                store.StoreSession(fresh, apiKey, normalizedSandbox);
                return fresh;
            }

            // Preserve immutable sandbox binding if already set on this session.
            var effectiveSandbox = existing.SandboxVaultId ?? normalizedSandbox;
            store.StoreSession(sessionId, apiKey, effectiveSandbox);
            return sessionId;
        }

        store.StoreSession(sessionId, apiKey, normalizedSandbox);
        return sessionId;
    }

    internal static McpSessionEntry? ReadSession(IMcpSessionStore store, string sessionId)
    {
        var entry = store.GetSession(sessionId);
        if (entry != null)
            return entry;

        // Backwards-compatible fallback for mocks/custom test stores that only implement GetApiKey.
        if (store is not RedisMcpSessionStore and not McpSessionStore)
        {
            var fallbackKey = store.GetApiKey(sessionId);
            if (!string.IsNullOrWhiteSpace(fallbackKey))
                return new McpSessionEntry(fallbackKey, SseStreamOwner.For(fallbackKey), null);
        }

        return null;
    }
}
