using ModelContextProtocol.Protocol;

namespace Knowz.MCP.Config;

/// <summary>
/// MCP protocol-revision behaviour shared by the auth middleware and the transport (spec
/// <c>MCP_Protocol_2026_07_28</c>).
///
/// The server speaks every revision the SDK supports: the handshake revisions 2024-11-05 .. 2025-11-25
/// (<c>initialize</c> + the app session id) and the stateless 2026-07-28 revision, where every request
/// carries its own protocol version, client capabilities and credentials and there is no
/// <c>Mcp-Session-Id</c>. The SDK serves both on <c>/mcp</c>; this class holds what Knowz layers on top.
/// </summary>
public static class McpProtocolSetup
{
    /// <summary>The first revision without the initialize handshake and Streamable HTTP sessions.</summary>
    public const string StatelessProtocolVersion = "2026-07-28";

    /// <summary>
    /// Default freshness hint for <c>tools/list</c> on 2026-07-28 (<c>ttlMs</c>). The tool surface is fixed per
    /// deployment (proxy vs self-hosted visibility is decided at startup), so clients may reuse the list
    /// instead of re-listing before every turn; a release that changes tools is picked up within this window.
    /// </summary>
    public const long DefaultToolsListTtlMs = 5 * 60 * 1000;

    /// <summary>Upper bound for the configured hint, so a typo cannot pin a stale tool list for days.</summary>
    public const long MaxToolsListTtlMs = 60 * 60 * 1000;

    /// <summary>
    /// True when the request declares a revision that has no sessions (header <c>MCP-Protocol-Version</c>
    /// &gt;= 2026-07-28). Revisions are ISO dates, so an ordinal comparison orders them; this is the same
    /// gate the SDK uses to route the request down its stateless path. Such requests must not mint, bind
    /// or echo an app session id: the client re-sends its credentials on every request.
    /// </summary>
    public static bool IsStatelessProtocolRequest(HttpContext context) =>
        IsStatelessProtocolVersion(context.Request.Headers["MCP-Protocol-Version"].FirstOrDefault());

    public static bool IsStatelessProtocolVersion(string? protocolVersion) =>
        !string.IsNullOrWhiteSpace(protocolVersion) &&
        StringComparer.Ordinal.Compare(protocolVersion.Trim(), StatelessProtocolVersion) >= 0;

    /// <summary>
    /// Resolves the <c>tools/list</c> freshness hint from <c>MCP:ToolsListCacheTtlSeconds</c>
    /// (env <c>MCP__ToolsListCacheTtlSeconds</c>); 0 disables client caching. Clamped to
    /// [0, <see cref="MaxToolsListTtlMs"/>].
    /// </summary>
    public static TimeSpan ResolveToolsListTtl(IConfiguration configuration)
    {
        // Parsed leniently: a malformed value (e.g. "5m") falls back to the default instead of failing startup,
        // and seconds are clamped before scaling so a huge value cannot overflow.
        var raw = configuration["MCP:ToolsListCacheTtlSeconds"];
        if (string.IsNullOrWhiteSpace(raw) ||
            !long.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromMilliseconds(DefaultToolsListTtlMs);
        return TimeSpan.FromMilliseconds(Math.Clamp(seconds, 0, MaxToolsListTtlMs / 1000) * 1000);
    }

    /// <summary>
    /// 2026-07-28 <c>tools/list</c>: deterministic (ordinal by name) order so client and LLM prompt caches
    /// stay warm, plus a cache hint. Scope is always <see cref="CacheScope.Private"/>: the list sits behind
    /// per-user auth, so shared intermediaries must not reuse it across tokens. Handshake revisions get
    /// the same order but no cache fields (those revisions do not define them).
    /// </summary>
    public static ListToolsResult ApplyToolsListPolicy(ListToolsResult result, string? protocolVersion, TimeSpan ttl)
    {
        if (result.Tools is { Count: > 1 } tools)
            result.Tools = tools.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

        if (IsStatelessProtocolVersion(protocolVersion))
        {
            result.TimeToLive ??= ttl;
            result.CacheScope = CacheScope.Private;
        }

        return result;
    }
}
