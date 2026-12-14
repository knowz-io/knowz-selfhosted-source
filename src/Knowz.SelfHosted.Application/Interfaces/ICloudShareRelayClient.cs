using Knowz.SelfHosted.Application.DTOs;

namespace Knowz.SelfHosted.Application.Interfaces;

/// <summary>
/// Outbound HTTPS client for the Knowz Cloud Share Relay API (<c>/api/v1/cloud-relay/shares</c>).
/// Validates target URLs through <see cref="Validators.IUrlValidator"/> on every call so SSRF
/// protections apply consistently.
/// </summary>
public interface ICloudShareRelayClient
{
    Task<CloudRelayShareDto> CreateShareAsync(
        string platformUrl,
        string apiKey,
        CloudRelayCreateSharePayload payload,
        CancellationToken ct = default);

    Task<List<CloudRelayShareDto>> ListSharesAsync(
        string platformUrl,
        string apiKey,
        CancellationToken ct = default);

    Task DeleteShareAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        CancellationToken ct = default);

    Task<List<CloudRelayContributionDto>> ListContributionsAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        CancellationToken ct = default);

    Task AckContributionsAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        IReadOnlyList<string> contributionIds,
        CancellationToken ct = default);
}

public enum CloudShareRelayErrorKind
{
    NotConfigured,
    InvalidUrl,
    InvalidRequest,
    Unauthorized,
    NotFound,
    RateLimited,
    UpstreamUnavailable
}

public sealed class CloudShareRelayException : Exception
{
    public CloudShareRelayErrorKind Kind { get; }

    public CloudShareRelayException(CloudShareRelayErrorKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    public CloudShareRelayException(CloudShareRelayErrorKind kind, string message, Exception inner)
        : base(message, inner)
    {
        Kind = kind;
    }
}
