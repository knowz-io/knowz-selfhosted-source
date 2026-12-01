namespace Knowz.MCP.Helpers;

/// <summary>
/// Builds the authorization-code redirect back to the MCP client (spec MCP_Protocol_2026_07_28 R11).
///
/// MCP 2026-07-28 adopts RFC 9207: authorization servers SHOULD return <c>iss</c> with the code, and clients
/// MUST compare a present <c>iss</c> with the issuer they discovered before redeeming the code (mix-up attack
/// defence). The value is exactly the <c>issuer</c> advertised in <c>/.well-known/oauth-authorization-server</c>
/// and <c>/.well-known/openid-configuration</c> (both from <see cref="ApiKeyValidator.GetBaseUrl"/>), which
/// also advertise <c>authorization_response_iss_parameter_supported: true</c>. Clients compare without
/// normalisation, so the same function must produce both values.
/// </summary>
public static class OAuthAuthorizationResponse
{
    public static string BuildRedirect(string redirectUri, string code, string? state, string issuer)
    {
        var query = $"code={Uri.EscapeDataString(code)}";
        // An empty state is still echoed (`state=`), as before; only an absent one is omitted.
        if (state is not null)
            query += $"&state={Uri.EscapeDataString(state)}";
        query += $"&iss={Uri.EscapeDataString(issuer)}";

        // A redirect_uri may legitimately carry its own query (RFC 6749 §3.1.2); append, never replace.
        var separator = redirectUri.Contains('?') ? (redirectUri.EndsWith('?') || redirectUri.EndsWith('&') ? "" : "&") : "?";
        return redirectUri + separator + query;
    }
}
