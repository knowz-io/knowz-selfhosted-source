using Knowz.Core.Enums;

namespace Knowz.SelfHosted.Application.Models;

/// <summary>
/// User data transfer object returned by auth and admin endpoints.
/// </summary>
public class UserDto
{
    public Guid Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
    public UserRole Role { get; set; }
    public Guid TenantId { get; set; }
    public string? TenantName { get; set; }
    public bool IsActive { get; set; }
    public bool MustChangePassword { get; set; }

    /// <summary>
    /// Always null on read DTOs (B4-R9-C1): plaintext API keys are never disclosed from user list/detail endpoints
    /// and are returned only once at generation time via POST /generate-api-key.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Indicates whether the user currently has an API key configured.
    /// </summary>
    public bool HasApiKey { get; set; }

    /// <summary>
    /// Non-sensitive masked representation of the user's API key (e.g. "ksh_****abcd"), or null if none.
    /// </summary>
    public string? ApiKeyMask { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    /// <summary>
    /// User's preferred IANA timezone (e.g. "America/New_York"). Null means
    /// no preference has been set — clients should fall back to their default
    /// (typically "America/New_York") rather than UTC.
    /// </summary>
    public string? TimeZonePreference { get; set; }
}
