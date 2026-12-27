using System.Net.Http.Json;
using Knowz.MCP.Services.Session;
using System.Security.Cryptography;
using System.Text;

namespace Knowz.MCP.Services;

/// <summary>Hosted OAuth v2 transport. The platform is the authoritative token store; no upstream credential is cached here.</summary>
internal sealed class McpDelegatedOAuthClient(IConfiguration configuration, IHttpClientFactory clients)
{
    internal const string EnabledKey = "MCP:DelegatedGrantsEnabled";
    internal const string AccessPrefix = "mcp_access_";
    internal const string CodePrefix = "mcp_code_";
    internal const string RefreshPrefix = "mcp_refresh_";
    internal const string BindingItem = "McpDelegatedSessionBinding";

    internal static bool IsEnabled(IConfiguration configuration) =>
        !string.Equals(configuration["MCP:BackendMode"], "selfhosted", StringComparison.OrdinalIgnoreCase)
        && configuration.GetValue<bool>(EnabledKey);

    internal Task<CodeWire?> PasswordCodeAsync(AuthorizationRequest request, string email, string password, CancellationToken ct) =>
        CreateCodeAsync("/api/v1/internal/mcp/authenticate", request, grant => new { email, password, grant }, ct);

    internal Task<CodeWire?> SsoCodeAsync(AuthorizationRequest request, string email, string provider, bool emailVerified,
        bool forcedSso, CancellationToken ct) =>
        CreateCodeAsync("/api/v1/internal/sso/resolve", request, grant => new { email, provider, emailVerified, forcedSso, grant }, ct);

    internal Task<CodeWire?> ExplicitKeyCodeAsync(AuthorizationRequest request, string apiKey, CancellationToken ct) =>
        CreateCodeAsync("/api/v1/internal/mcp/delegated/explicit-key/code", request, grant => new { apiKey, grant }, ct);

    internal Task<TokenResult?> ExplicitKeyTokensAsync(string apiKey, string clientId, string? scope, CancellationToken ct) =>
        ReadTokensAsync("/api/v1/internal/mcp/delegated/explicit-key/tokens", new { apiKey, clientId, scope }, ct);

    internal Task<TokenResult?> ExchangeCodeAsync(string code, string clientId, string redirectUri, string verifier, CancellationToken ct) =>
        ReadTokensAsync("/api/v1/internal/mcp/delegated/exchange", new { code, clientId, redirectUri, verifier }, ct);

    internal Task<TokenResult?> RefreshAsync(string token, string clientId, CancellationToken ct) =>
        ReadTokensAsync("/api/v1/internal/mcp/delegated/refresh", new { token, clientId }, ct);

    internal async Task<AuthorityWire?> ValidateAsync(string token, CancellationToken ct)
    {
        if (!HasTokenShape(token, AccessPrefix)) return null;
        var response = await SendAsync<AuthorityEnvelope>("/api/v1/internal/mcp/delegated/validate", new { token }, ct);
        return response is { GrantVersion: 2, Authority.FamilyId: { } id } && id != Guid.Empty ? response.Authority : null;
    }

    internal async Task RevokeAsync(string token, string clientId, CancellationToken ct)
    {
        using var request = Request("/api/v1/internal/mcp/delegated/revoke", new { token, clientId });
        using var response = await clients.CreateClient("McpApiClient").SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    private async Task<CodeWire?> CreateCodeAsync(string path, AuthorizationRequest request,
        Func<BindingWire, object> body, CancellationToken ct)
    {
        if (request.CodeChallengeMethod != "S256" || !Guid.TryParse(request.RequestId, out var id) || id == Guid.Empty
            || request.ExpiresAt <= DateTime.UtcNow) return null;
        var binding = new BindingWire(id, request.ClientId, request.RedirectUri, request.Scope, "knowz-mcp", request.CodeChallenge);
        var code = await SendAsync<CodeWire>(path, body(binding), ct);
        return code is { GrantVersion: 2, GrantKind: "authorization_code" }
            && HasTokenShape(code.Code, CodePrefix) ? code : null;
    }

    private async Task<TokenResult?> ReadTokensAsync(string path, object body, CancellationToken ct)
    {
        var response = await SendAsync<TokensEnvelope>(path, body, ct);
        var tokens = response?.Tokens;
        if (response?.GrantVersion != 2 || tokens is null || !HasTokenShape(tokens.AccessToken, AccessPrefix)
            || !HasTokenShape(tokens.RefreshToken, RefreshPrefix) || tokens.ExpiresIn <= 0 || tokens.RefreshExpiresIn <= 0) return null;
        return new()
        {
            AccessToken = tokens.AccessToken, RefreshToken = tokens.RefreshToken,
            TokenType = "Bearer", ExpiresIn = tokens.ExpiresIn, Scope = tokens.Scope, RefreshExpiresIn = tokens.RefreshExpiresIn
        };
    }

    private async Task<T?> SendAsync<T>(string path, object body, CancellationToken ct) where T : class
    {
        using var request = Request(path, body);
        try
        {
            using var response = await clients.CreateClient("McpApiClient").SendAsync(request, ct);
            if ((int)response.StatusCode >= 500)
                throw new HttpRequestException("The delegated credential authority is unavailable.", null, response.StatusCode);
            if (!response.IsSuccessStatusCode) return null;
            var envelope = await response.Content.ReadFromJsonAsync<Envelope<T>>(cancellationToken: ct);
            return envelope is { Success: true } ? envelope.Data : null;
        }
        catch (HttpRequestException exception)
        {
            throw new SessionStoreUnavailableException("delegated_grant.authority", exception);
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            throw new SessionStoreUnavailableException("delegated_grant.authority", exception);
        }
    }

    private HttpRequestMessage Request(string path, object body)
    {
        var url = configuration["Knowz:BaseUrl"] ?? throw new InvalidOperationException("Knowz:BaseUrl is required");
        var key = configuration["MCP:ServiceKey"];
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("MCP:ServiceKey is required");
        var request = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + path) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Service-Key", key);
        return request;
    }

    internal static bool HasTokenShape(string? token, string prefix) => token is not null
        && token.Length == prefix.Length + 43 && token.StartsWith(prefix, StringComparison.Ordinal)
        && token[prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // A non-credential session binding. It identifies the authorizing family, or a deliberately
    // supplied direct key, without writing the bearer into either a local or Redis session record.
    internal static string FamilyBinding(Guid familyId) => "mcp_bound_family_" + Digest(familyId.ToString("N"));
    internal static string KeyBinding(string apiKey) => "mcp_bound_key_" + Digest(apiKey);

    internal static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed record BindingWire(Guid RequestId, string ClientId, string RedirectUri, string Scope, string Audience, string CodeChallenge);
    private sealed record Envelope<T>(bool Success, T? Data);
    internal sealed record CodeWire(int GrantVersion, string GrantKind, string Code);
    private sealed record TokensEnvelope(int GrantVersion, TokensWire Tokens);
    private sealed record TokensWire(string AccessToken, string RefreshToken, int ExpiresIn, string Scope, int RefreshExpiresIn);
    private sealed record AuthorityEnvelope(int GrantVersion, AuthorityWire Authority);
    internal sealed record AuthorityWire(Guid FamilyId, Guid? UserId, string Email, string Scope, bool IsTenantCredential);
}
