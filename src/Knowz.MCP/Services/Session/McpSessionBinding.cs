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
    public static string? BindOrRotate(IMcpSessionStore store, string? sessionId, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        var existing = store.GetApiKey(sessionId);
        if (existing != null && !string.Equals(existing, apiKey, StringComparison.Ordinal))
        {
            var fresh = Guid.NewGuid().ToString();
            store.StoreApiKey(fresh, apiKey);
            return fresh;
        }

        store.StoreApiKey(sessionId, apiKey);
        return sessionId;
    }
}
