using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Knowz.Core.Configuration;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.SelfHosted.API.Services;
using Knowz.SelfHosted.Application.Extensions;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Knowz.SelfHosted.API.Middleware;

/// <summary>
/// Dual authentication middleware supporting JWT Bearer tokens, per-user API keys (ksh_ prefix),
/// and legacy single API key for backward compatibility.
/// Enforces live DB user status, Tenant.IsActive, and live UserTenantMemberships / role on every request.
/// </summary>
public class AuthenticationMiddleware
{
    private enum AuthOutcome
    {
        NotApplicable,
        Authenticated,
        Unauthorized,
        Forbidden
    }

    private readonly RequestDelegate _next;
    private readonly SelfHostedOptions _options;
    private readonly ILogger<AuthenticationMiddleware> _logger;

    private static readonly string[] PublicPathPrefixes = ["/healthz", "/swagger", "/index.html", "/api/v1/auth/login", "/api/v1/auth/select-tenant", "/api/v1/auth/sso", "/api/v1/internal/",
        // SH_ENTERPRISE_CREDENTIAL_BOOTSTRAP §3.4: status endpoint is intentionally
        // anonymous so deploy tooling can poll without credentials. Response shape
        // is intentionally trivial ({ready: bool}) — no recon value. Rate-limit
        // policy "auth" is applied on the endpoint to cap enumeration budget.
        "/api/bootstrap/status"];

    public AuthenticationMiddleware(
        RequestDelegate next,
        IOptions<SelfHostedOptions> options,
        ILogger<AuthenticationMiddleware> logger)
    {
        _next = next;
        _options = options.Value;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";

        // Always allow public paths and static files
        if (IsPublicPath(path) || IsStaticFile(path))
        {
            await _next(context);
            return;
        }

        // Allow GET requests for non-API paths (SPA routes that fall back to index.html)
        if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
            context.Request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        // Try to authenticate via JWT, per-user API key, or legacy API key
        var (outcome, errorMessage) = await TryAuthenticateJwtAsync(context);
        if (outcome == AuthOutcome.NotApplicable)
            (outcome, errorMessage) = await TryAuthenticateUserApiKeyAsync(context);
        if (outcome == AuthOutcome.NotApplicable)
            (outcome, errorMessage) = await TryAuthenticateLegacyApiKeyAsync(context);

        if (outcome == AuthOutcome.Authenticated)
        {
            if (RequiresPasswordChange(context.User) && !IsPasswordChangePath(path))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "Change the temporary administrator password before continuing.",
                    code = "PASSWORD_CHANGE_REQUIRED"
                });
                return;
            }
            await _next(context);
            return;
        }

        if (outcome == AuthOutcome.Forbidden)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = errorMessage ?? "Access denied. Tenant is inactive or membership has been revoked."
            });
            return;
        }

        // No valid auth provided
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Authentication required. Provide a JWT Bearer token, X-Api-Key header, or Authorization: Bearer header."
        });
    }

    private static bool RequiresPasswordChange(ClaimsPrincipal principal) =>
        string.Equals(
            principal.FindFirst("password_change_required")?.Value,
            "true",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsPasswordChangePath(string path) =>
        path.Equals("/api/v1/auth/me", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/api/v1/account/change-password", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Tries to authenticate using a JWT Bearer token from the Authorization header
    /// and validates live user status, active tenant, active membership, and live role against DB.
    /// </summary>
    private async Task<(AuthOutcome Outcome, string? ErrorMessage)> TryAuthenticateJwtAsync(HttpContext context)
    {
        var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return (AuthOutcome.NotApplicable, null);
        }

        var token = authHeader[7..].Trim();

        // If it starts with ksh_, it's a user API key, not a JWT
        if (token.StartsWith("ksh_", StringComparison.Ordinal))
        {
            return (AuthOutcome.NotApplicable, null);
        }

        // Fail-closed when JwtSecret is missing or <32 chars. SelfHostedOptionsValidator
        // normally prevents this state at startup; this is a defense-in-depth guard.
        // Never substitute a literal fallback — that was the 2026-04 P0-3 finding.
        if (string.IsNullOrWhiteSpace(_options.JwtSecret) || _options.JwtSecret.Length < 32)
        {
            _logger.LogCritical(
                "SelfHosted:JwtSecret is missing or <32 chars; JWT request rejected. " +
                "Set SelfHosted:JwtSecret (>=32 chars, cryptographically random).");
            return (AuthOutcome.Unauthorized, null);
        }

        ClaimsPrincipal principal;
        try
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.JwtSecret));
            var tokenHandler = new JwtSecurityTokenHandler();

            principal = tokenHandler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = _options.JwtIssuer,
                ValidateAudience = true,
                ValidAudience = _options.JwtIssuer,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                ClockSkew = TimeSpan.FromMinutes(1)
            }, out _);
        }
        catch (SecurityTokenException ex)
        {
            _logger.LogWarning("JWT validation failed: {Error}", ex.Message);
            return (AuthOutcome.Unauthorized, null);
        }

        var userIdClaim = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                       ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var tenantIdClaim = principal.FindFirst("tenantId")?.Value;
        var roleClaim = principal.FindFirst(ClaimTypes.Role)?.Value
                     ?? principal.FindFirst("role")?.Value;

        if (!Guid.TryParse(userIdClaim, out var userId) ||
            !Guid.TryParse(tenantIdClaim, out var claimTenantId) ||
            string.IsNullOrWhiteSpace(roleClaim) ||
            !Enum.TryParse<UserRole>(roleClaim, ignoreCase: true, out var jwtRole))
        {
            _logger.LogWarning("JWT is missing required user/tenant/role claims.");
            return (AuthOutcome.Unauthorized, null);
        }

        var db = context.RequestServices?.GetService<SelfHostedDbContext>();
        if (db is null)
        {
            _logger.LogCritical("SelfHostedDbContext unavailable during JWT authentication; failing closed.");
            return (AuthOutcome.Unauthorized, null);
        }

        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user is null)
        {
            _logger.LogWarning("JWT rejected: user {UserId} not found.", userId);
            return (AuthOutcome.Unauthorized, null);
        }

        if (!user.IsActive)
        {
            _logger.LogWarning("JWT rejected: user {UserId} is inactive.", userId);
            return (AuthOutcome.Forbidden, "User account is inactive.");
        }

        var (resolved, failure) = await TenantMembershipResolver.ResolveForSpecificTenantAsync(db, user, claimTenantId);
        if (resolved is null)
        {
            _logger.LogWarning("JWT rejected for user {UserId} in tenant {TenantId}: {Failure}",
                userId, claimTenantId, failure);
            return (AuthOutcome.Forbidden, failure == TenantResolutionFailure.TenantInactive
                ? "Tenant is inactive."
                : "Tenant membership is inactive or has been revoked.");
        }

        // Reject stale JWTs whose claimed role exceeds the user's current live DB role (e.g., demoted Admin/SuperAdmin).
        if (TenantMembershipResolver.GetRolePrivilegeOrder(jwtRole) >
            TenantMembershipResolver.GetRolePrivilegeOrder(resolved.Role))
        {
            _logger.LogWarning(
                "JWT rejected for user {UserId} in tenant {TenantId}: token role {TokenRole} exceeds live role {LiveRole}.",
                userId, claimTenantId, jwtRole, resolved.Role);
            return (AuthOutcome.Forbidden, "Session role is no longer valid. Please sign in again.");
        }

        // Validate optional X-Tenant-Id override for live SuperAdmin callers so inactive/nonexistent tenants are never targeted.
        var effectiveTenantId = resolved.TenantId;
        if (resolved.Role == UserRole.SuperAdmin)
        {
            var overrideHeader = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(overrideHeader))
            {
                if (!Guid.TryParse(overrideHeader, out var overrideTenantId) ||
                    !await TenantMembershipResolver.IsTenantActiveStrictAsync(db, overrideTenantId))
                {
                    _logger.LogWarning("SuperAdmin {UserId} supplied invalid or inactive X-Tenant-Id {Header}.",
                        userId, overrideHeader);
                    return (AuthOutcome.Forbidden, "Requested tenant is inactive or does not exist.");
                }

                effectiveTenantId = overrideTenantId;
            }
        }

        var mustChangePassword = user.MustChangePassword || RequiresPasswordChange(principal);
        context.User = BuildVerifiedPrincipal(user, resolved.TenantId, resolved.Role, mustChangePassword, "Bearer");
        context.Items[HttpTenantProvider.VerifiedTenantIdItemName] = effectiveTenantId;
        return (AuthOutcome.Authenticated, null);
    }

    /// <summary>
    /// Tries to authenticate using a per-user API key (ksh_ prefix) via X-Api-Key header
    /// or Authorization: Bearer with ksh_ prefix.
    /// Enforces User.IsActive, Tenant.IsActive, and live UserTenantMemberships for both default
    /// and X-Tenant-Id contexts without falling back to stale User.TenantId / User.Role.
    /// </summary>
    private async Task<(AuthOutcome Outcome, string? ErrorMessage)> TryAuthenticateUserApiKeyAsync(HttpContext context)
    {
        var apiKey = ApiKeyExtractor.Extract(context);

        if (string.IsNullOrWhiteSpace(apiKey))
            return (AuthOutcome.NotApplicable, null);

        // Only handle ksh_ prefixed keys here
        if (!apiKey.StartsWith("ksh_", StringComparison.Ordinal))
            return (AuthOutcome.NotApplicable, null);

        try
        {
            // No fallback secret: SelfHostedOptionsValidator ensures JwtSecret is >=32 chars
            // at startup. If we somehow reach here with an empty/short secret (e.g. validator
            // bypassed), fail-closed rather than accepting the request.
            if (string.IsNullOrWhiteSpace(_options.JwtSecret) || _options.JwtSecret.Length < 32)
            {
                _logger.LogCritical(
                    "SelfHosted:JwtSecret is missing or <32 chars at user-API-key auth path. " +
                    "Request rejected. Check SelfHostedOptionsValidator registration.");
                return (AuthOutcome.Unauthorized, null);
            }

            var db = context.RequestServices?.GetService<SelfHostedDbContext>();
            if (db is null)
            {
                _logger.LogCritical("SelfHostedDbContext unavailable during user API key authentication; failing closed.");
                return (AuthOutcome.Unauthorized, null);
            }

            var user = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.ApiKey == apiKey);

            if (user is null || !user.IsActive)
            {
                _logger.LogWarning("Invalid or inactive user API key from {RemoteIp}", context.Connection.RemoteIpAddress);
                return (AuthOutcome.Unauthorized, null);
            }

            Guid effectiveTenantId;
            UserRole effectiveRole;

            var tenantIdHeader = context.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(tenantIdHeader))
            {
                if (!Guid.TryParse(tenantIdHeader, out var requestedTenantId))
                {
                    _logger.LogWarning("User {UserId} provided malformed X-Tenant-Id header.", user.Id);
                    return (AuthOutcome.Forbidden, "Invalid X-Tenant-Id header.");
                }

                var (overrideResolved, overrideFailure) =
                    await TenantMembershipResolver.ResolveForSpecificTenantAsync(db, user, requestedTenantId);

                if (overrideResolved is not null)
                {
                    effectiveTenantId = overrideResolved.TenantId;
                    effectiveRole = overrideResolved.Role;
                    _logger.LogDebug("API key user {UserId} tenant context overridden to {TenantId}", user.Id, requestedTenantId);
                }
                else
                {
                    // Allow cross-tenant override ONLY for live verified SuperAdmin targeting an active tenant.
                    var (defaultResolved, _) = await TenantMembershipResolver.ResolveDefaultActiveMembershipAsync(db, user);
                    if (defaultResolved?.Role == UserRole.SuperAdmin &&
                        await TenantMembershipResolver.IsTenantActiveStrictAsync(db, requestedTenantId))
                    {
                        effectiveTenantId = requestedTenantId;
                        effectiveRole = UserRole.SuperAdmin;
                    }
                    else
                    {
                        _logger.LogWarning(
                            "User {UserId} requested tenant {TenantId} via X-Tenant-Id but access denied: {Failure}",
                            user.Id, requestedTenantId, overrideFailure);
                        return (AuthOutcome.Forbidden, overrideFailure == TenantResolutionFailure.TenantInactive
                            ? "Tenant is inactive."
                            : "User does not have an active membership in the requested tenant.");
                    }
                }
            }
            else
            {
                var (resolved, failure) = await TenantMembershipResolver.ResolveDefaultActiveMembershipAsync(db, user);
                if (resolved is null)
                {
                    _logger.LogWarning("API key auth rejected for user {UserId}: {Failure}", user.Id, failure);
                    return (AuthOutcome.Forbidden, failure == TenantResolutionFailure.TenantInactive
                        ? "Tenant is inactive."
                        : "User does not have an active membership in any active tenant.");
                }

                effectiveTenantId = resolved.TenantId;
                effectiveRole = resolved.Role;
            }

            context.User = BuildVerifiedPrincipal(user, effectiveTenantId, effectiveRole, user.MustChangePassword, "ApiKey");
            context.Items[HttpTenantProvider.VerifiedTenantIdItemName] = effectiveTenantId;
            return (AuthOutcome.Authenticated, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("User API key validation error: {Error}", ex.Message);
            return (AuthOutcome.Unauthorized, null);
        }
    }

    /// <summary>
    /// Legacy single API key authentication for backward compatibility.
    /// If SelfHostedOptions.ApiKey is set AND no JWT/user-API-key was provided,
    /// checks the provided key against the configured global key.
    /// </summary>
    private async Task<(AuthOutcome Outcome, string? ErrorMessage)> TryAuthenticateLegacyApiKeyAsync(HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            return (AuthOutcome.NotApplicable, null);

        var providedKey = ApiKeyExtractor.Extract(context);
        if (string.IsNullOrWhiteSpace(providedKey))
            return (AuthOutcome.NotApplicable, null);

        // Don't handle ksh_ keys as legacy
        if (providedKey.StartsWith("ksh_", StringComparison.Ordinal))
            return (AuthOutcome.NotApplicable, null);

        var configuredBytes = Encoding.UTF8.GetBytes(_options.ApiKey);
        var providedBytes = Encoding.UTF8.GetBytes(providedKey);

        if (configuredBytes.Length != providedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(configuredBytes, providedBytes))
        {
            _logger.LogWarning("Invalid legacy API key from {RemoteIp}", context.Connection.RemoteIpAddress);
            return (AuthOutcome.Unauthorized, null);
        }

        // Reject legacy API key if the configured default tenant has been explicitly suspended.
        var db = context.RequestServices?.GetService<SelfHostedDbContext>();
        if (db is not null &&
            !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, _options.TenantId))
        {
            _logger.LogWarning("Legacy API key rejected: default tenant {TenantId} is inactive.", _options.TenantId);
            return (AuthOutcome.Forbidden, "Tenant is inactive.");
        }

        // SEC_P0Triage §Rule 7: legacy key is scoped to a dedicated "LegacyApiKey"
        // role — NOT SuperAdmin. AuthorizationHelpers.IsSuperAdmin / IsAdminOrAbove
        // therefore return false for legacy callers, so /api/superadmin/*,
        // /api/config/*, /api/users/*, /api/admin/* endpoints return 403.
        // The legacy key retains read/write access to knowledge endpoints for
        // backward compatibility until the 2026-06-18 sunset tracked as
        // SEC_LegacyApiKeyRemoval.
        _logger.LogWarning(
            "Legacy API key used from {RemoteIp} — deprecated, scheduled for removal 2026-06-18. " +
            "Migrate callers to per-user ksh_ keys (POST /api/v1/apikeys).",
            context.Connection.RemoteIpAddress);

        var claims = new[]
        {
            new Claim(ClaimTypes.Name, "legacy-api-key"),
            new Claim(ClaimTypes.Role, "LegacyApiKey"),
            new Claim("role", "LegacyApiKey")
        };
        var identity = new ClaimsIdentity(claims, "ApiKey");
        context.User = new ClaimsPrincipal(identity);

        return (AuthOutcome.Authenticated, null);
    }

    private static ClaimsPrincipal BuildVerifiedPrincipal(
        User user, Guid tenantId, UserRole liveRole, bool mustChangePassword, string authenticationType)
    {
        var displayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
        var roleName = liveRole.ToString();
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, displayName),
            new("name", displayName),
            new("tenantId", tenantId.ToString()),
            new(ClaimTypes.Role, roleName),
            new("role", roleName)
        };

        if (mustChangePassword)
            claims.Add(new Claim("password_change_required", "true"));

        var identity = new ClaimsIdentity(claims, authenticationType, ClaimTypes.Name, ClaimTypes.Role);
        return new ClaimsPrincipal(identity);
    }

    private static bool IsPublicPath(string path) =>
        PublicPathPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsStaticFile(string path) =>
        path.Contains('.') && !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
}
