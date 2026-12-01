using StackExchange.Redis;

namespace Knowz.MCP.Services.Health;

/// <summary>Result of checking the shared state store (Redis) for <c>/health/ready</c>.</summary>
public sealed record SharedStateReadiness(bool Ready, string Store, string? Error);

/// <summary>
/// OPS_ZeroDowntimeDeploys R17: reports whether the shared OAuth/session/SSO state (Redis) is reachable.
/// <c>/health/ready</c> shows it as a degraded field, never a 503: a Redis outage affects every copy at
/// once, so failing readiness on it would take all copies out together.
/// </summary>
public interface ISharedStateReadinessProbe
{
    Task<SharedStateReadiness> CheckAsync(CancellationToken cancellationToken);
}

/// <summary>No Redis configured: state is process memory, nothing to probe (single-copy installs).</summary>
public sealed class InMemorySharedStateReadinessProbe : ISharedStateReadinessProbe
{
    public Task<SharedStateReadiness> CheckAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new SharedStateReadiness(true, "in-memory", null));
}

/// <summary>PINGs Redis through the shared multiplexer with a short timeout.</summary>
public sealed class RedisSharedStateReadinessProbe : ISharedStateReadinessProbe
{
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(2);
    private readonly IConnectionMultiplexer _redis;

    public RedisSharedStateReadinessProbe(IConnectionMultiplexer redis) => _redis = redis;

    public async Task<SharedStateReadiness> CheckAsync(CancellationToken cancellationToken)
    {
        if (!_redis.IsConnected)
            return new SharedStateReadiness(false, "redis", "not connected");

        try
        {
            await _redis.GetDatabase().PingAsync().WaitAsync(PingTimeout, cancellationToken);
            return new SharedStateReadiness(true, "redis", null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new SharedStateReadiness(false, "redis", ex.GetType().Name);
        }
    }
}
