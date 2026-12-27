using System.Security.Cryptography;
using System.Text;
using Knowz.Core.Enums;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

/// <summary>
/// Internal endpoints called by the MCP server for authentication.
/// All endpoints are protected by X-Service-Key header validation.
/// </summary>
public static class InternalMcpEndpoints
{
    public static void MapInternalMcpEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/internal").WithTags("Internal MCP");

        group.MapPost("/mcp/authenticate", AuthenticateAsync);
        group.MapPost("/sso/resolve", SSOResolveAsync);
        group.MapGet("/sso/config", GetSSOConfig);
    }

    /// <summary>
    /// Authenticates a user by username/password and returns their API key.
    /// Called by the MCP server OAuth flow when a user logs in with credentials.
    /// </summary>
    private static async Task<IResult> AuthenticateAsync(
        McpAuthenticateRequest request,
        IAuthService authService,
        IUserManagementService userManagementService,
        SelfHostedDbContext db,
        HttpContext httpContext,
        IConfiguration configuration,
        ILogger<Program> logger)
    {
        if (!ValidateServiceKey(httpContext, configuration))
            return Results.Json(new { success = false, error = "Unauthorized" }, statusCode: 401);

        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
            return Results.BadRequest(new { success = false, error = "Username and password are required" });

        try
        {
            var authResult = await authService.LoginAsync(request.Username, request.Password);
            var user = authResult.User;

            var dbUser = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == user.Id);
            if (dbUser is null || !dbUser.IsActive)
                return Results.Json(new { success = false, error = "Invalid username or password" }, statusCode: 401);

            // Resolve live active memberships in active tenants BEFORE ever fetching or generating an API key
            var (activeMemberships, failure) = await TenantMembershipResolver.ResolveActiveMembershipsAsync(db, dbUser);
            if (activeMemberships.Count == 0)
            {
                return Results.Json(
                    new
                    {
                        success = false,
                        error = failure == TenantResolutionFailure.TenantInactive
                            ? "Tenant is inactive"
                            : "User does not have an active membership in any active tenant"
                    },
                    statusCode: 403);
            }

            if (request.TenantId.HasValue)
            {
                // Caller specified a tenant - validate active membership in active tenant
                var membership = activeMemberships.FirstOrDefault(m => m.TenantId == request.TenantId.Value);
                if (membership == null)
                {
                    return Results.Json(
                        new { success = false, error = "User does not have access to the specified tenant" },
                        statusCode: 403);
                }

                var selectedApiKey = await GetOrGenerateApiKeyAsync(db, userManagementService, user.Id, logger);
                return Results.Ok(new
                {
                    success = true,
                    data = new
                    {
                        apiKey = selectedApiKey,
                        email = user.Email,
                        displayName = user.DisplayName,
                        userId = user.Id,
                        tenantId = membership.TenantId,
                    }
                });
            }

            var apiKey = await GetOrGenerateApiKeyAsync(db, userManagementService, user.Id, logger);

            if (activeMemberships.Count >= 2)
            {
                // Multiple active tenants - client must select
                return Results.Ok(new
                {
                    success = true,
                    requiresTenantSelection = true,
                    data = new
                    {
                        apiKey,
                        userId = user.Id,
                        tenants = activeMemberships.Select(m => new
                        {
                            tenantId = m.TenantId,
                            tenantName = m.TenantName,
                            role = m.Role.ToString(),
                        })
                    }
                });
            }

            // Strictly use the verified single active membership (never fall back to stale user.TenantId)
            var resolvedTenantId = activeMemberships[0].TenantId;

            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    apiKey,
                    email = user.Email,
                    displayName = user.DisplayName,
                    userId = user.Id,
                    tenantId = resolvedTenantId,
                }
            });
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Json(new { success = false, error = "Invalid username or password" }, statusCode: 401);
        }
    }

    private static async Task<string> GetOrGenerateApiKeyAsync(
        SelfHostedDbContext db,
        IUserManagementService userManagementService,
        Guid userId,
        ILogger<Program> logger)
    {
        var apiKey = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.ApiKey)
            .FirstOrDefaultAsync();
        if (string.IsNullOrEmpty(apiKey))
        {
            apiKey = await userManagementService.GenerateApiKeyAsync(userId);
            logger.LogInformation("Generated API key for user {UserId} via MCP authenticate", userId);
        }
        return apiKey;
    }

    /// <summary>
    /// Resolves an email address to an API key. Called by the MCP server SSO flow.
    /// Mirrors the platform endpoint at /api/v1/internal/sso/resolve.
    /// </summary>
    private static async Task<IResult> SSOResolveAsync(
        SSOResolveRequest request,
        IUserManagementService userManagementService,
        SelfHostedDbContext db,
        HttpContext httpContext,
        IConfiguration configuration,
        ILogger<Program> logger)
    {
        if (!ValidateServiceKey(httpContext, configuration))
            return Results.Json(new { success = false, error = "Unauthorized" }, statusCode: 401);

        if (string.IsNullOrWhiteSpace(request.Email))
            return Results.BadRequest(new { success = false, error = "Email is required" });

        if (request.EmailVerified == false)
            return Results.Json(new { success = false, error = "Email address is not verified" }, statusCode: 403);

        var normalizedEmail = request.Email.Trim().ToLowerInvariant();

        // Look up user by email
        var user = await db.Users
            .Include(u => u.Tenant)
            .FirstOrDefaultAsync(u => u.Email != null
                                   && u.Email.ToLower() == normalizedEmail
                                   && u.IsActive);

        string resolvedTenantName = "Unknown";
        if (user != null)
        {
            var (resolvedMembership, failure) = await TenantMembershipResolver.ResolveDefaultActiveMembershipAsync(db, user);
            if (resolvedMembership is null)
            {
                return Results.Json(
                    new
                    {
                        success = false,
                        error = failure == TenantResolutionFailure.TenantInactive
                            ? "Tenant is inactive"
                            : "User does not have an active membership in any active tenant"
                    },
                    statusCode: 403);
            }

            resolvedTenantName = resolvedMembership.TenantName;
        }

        if (user == null)
        {
            // Auto-provision if enabled
            var autoProvision = configuration.GetValue<bool>("SSO:AutoProvisionUsers");
            if (!autoProvision)
            {
                return Results.Json(
                    new { success = false, error = "No account found for this email" },
                    statusCode: 404);
            }

            // Create user via SSO auto-provisioning in an active tenant
            var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.IsActive);
            if (tenant == null)
            {
                return Results.Json(
                    new { success = false, error = "No active tenant configured" },
                    statusCode: 500);
            }

            user = new Knowz.Core.Entities.User
            {
                TenantId = tenant.Id,
                Username = normalizedEmail,
                Email = normalizedEmail,
                DisplayName = normalizedEmail,
                PasswordHash = "SSO_ONLY_NO_PASSWORD",
                Role = Knowz.Core.Enums.UserRole.User,
                IsActive = true,
                OAuthProvider = request.Provider,
                OAuthEmail = normalizedEmail,
                LastLoginAt = DateTime.UtcNow,
            };

            db.Users.Add(user);
            await db.SaveChangesAsync();

            // Create tenant membership for auto-provisioned user
            var membership = new UserTenantMembership
            {
                UserId = user.Id,
                TenantId = tenant.Id,
                Role = UserRole.User,
                IsActive = true,
                JoinedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.UserTenantMemberships.Add(membership);
            await db.SaveChangesAsync();

            user.Tenant = tenant;
            resolvedTenantName = tenant.Name;
            logger.LogInformation("Auto-provisioned SSO user {Email} via MCP SSO resolve", normalizedEmail);
        }

        // Get or generate API key
        var apiKey = user.ApiKey;
        if (string.IsNullOrEmpty(apiKey))
        {
            apiKey = await userManagementService.GenerateApiKeyAsync(user.Id);
            logger.LogInformation("Generated API key for user {UserId} via MCP SSO resolve", user.Id);
        }

        // Update login tracking
        user.LastLoginAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        // Response shape matches platform InternalSSOEndpoints
        return Results.Ok(new
        {
            success = true,
            data = new
            {
                apiKey,
                email = normalizedEmail,
                tenantName = resolvedTenantName,
                userId = user.Id,
            }
        });
    }

    /// <summary>
    /// Returns SSO provider configuration for the MCP server.
    /// The MCP server calls this to discover which SSO providers are configured.
    /// </summary>
    private static IResult GetSSOConfig(
        HttpContext httpContext,
        IConfiguration configuration)
    {
        if (!ValidateServiceKey(httpContext, configuration))
            return Results.Json(new { success = false, error = "Unauthorized" }, statusCode: 401);

        var isEnabled = configuration.GetValue<bool>("SSO:Enabled");
        var providers = new List<object>();

        if (isEnabled)
        {
            var msClientId = configuration["SSO:Microsoft:ClientId"];
            if (!string.IsNullOrEmpty(msClientId))
            {
                var directoryTenantId = configuration["SSO:Microsoft:DirectoryTenantId"];
                var allowedTenantIds = ParseAllowedMicrosoftTenantIds(directoryTenantId);
                string authority;
                if (allowedTenantIds.Count == 1)
                {
                    authority = $"https://login.microsoftonline.com/{allowedTenantIds[0]}/v2.0";
                }
                else if (allowedTenantIds.Count > 1)
                {
                    authority = "https://login.microsoftonline.com/common/v2.0";
                }
                else if (!string.IsNullOrWhiteSpace(directoryTenantId) && !directoryTenantId.Contains(','))
                {
                    authority = $"https://login.microsoftonline.com/{directoryTenantId.Trim()}/v2.0";
                }
                else
                {
                    authority = "https://login.microsoftonline.com/common/v2.0";
                }

                providers.Add(new
                {
                    provider = "Microsoft",
                    displayName = "Sign in with Microsoft",
                    clientId = msClientId,
                    authority,
                    allowedTenantIds,
                    configured = true,
                });
            }

            var googleClientId = configuration["SSO:Google:ClientId"];
            if (!string.IsNullOrEmpty(googleClientId))
            {
                providers.Add(new
                {
                    provider = "Google",
                    displayName = "Sign in with Google",
                    clientId = googleClientId,
                    authority = "https://accounts.google.com",
                    configured = true,
                });
            }
        }

        return Results.Ok(new { success = true, data = new { enabled = isEnabled, providers } });
    }

    private static List<string> ParseAllowedMicrosoftTenantIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<string>();

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s =>
                !s.Equals("common", StringComparison.OrdinalIgnoreCase) &&
                !s.Equals("organizations", StringComparison.OrdinalIgnoreCase) &&
                !s.Equals("consumers", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(s, out _))
            .Select(s => Guid.Parse(s).ToString("D"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool ValidateServiceKey(HttpContext httpContext, IConfiguration configuration)
    {
        var expectedKey = configuration["MCP:ServiceKey"];
        var providedKey = httpContext.Request.Headers["X-Service-Key"].FirstOrDefault();

        if (string.IsNullOrEmpty(expectedKey) || string.IsNullOrEmpty(providedKey))
            return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expectedKey);
        var providedBytes = Encoding.UTF8.GetBytes(providedKey);

        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }
}

public class McpAuthenticateRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public Guid? TenantId { get; set; }
}

public class SSOResolveRequest
{
    public string Email { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public bool? EmailVerified { get; set; }
    public bool ForcedSso { get; set; }
}
