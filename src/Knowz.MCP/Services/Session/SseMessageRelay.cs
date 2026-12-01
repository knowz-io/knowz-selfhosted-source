using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace Knowz.MCP.Services.Session;

/// <summary>
/// OPS_ZeroDowntimeDeploys R17: legacy SSE across MCP copies. The <c>/sse</c> stream is held by one copy;
/// a <c>/message</c> POST routed to another copy is relayed to the holder. Production uses Redis pub/sub
/// (channel <c>mcp:sse:{sessionId}:{owner}</c>); without Redis there is one copy and the in-process relay
/// is used. Every registration is bound to its owner (<see cref="SseStreamOwner"/>), so a caller with a
/// different API key who learns a session id finds no live session and cannot inject into the stream.
/// </summary>
public interface ISseMessageRelay
{
    /// <summary>Called by the copy holding the stream; dispose to stop receiving.</summary>
    Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, Func<string, string, Task> deliver, CancellationToken cancellationToken);

    /// <summary>True when some copy holds a stream for <paramref name="sessionId"/> owned by <paramref name="owner"/>.</summary>
    Task<bool> IsSessionLiveAsync(string sessionId, string owner, CancellationToken cancellationToken);

    /// <summary>Sends a serialized event to the holder; false when no copy holds that owner's stream.</summary>
    Task<bool> PublishAsync(string sessionId, string owner, string eventType, string json, CancellationToken cancellationToken);
}

/// <summary>
/// Owner identity of a legacy SSE stream: SHA-256 of the API key (hex, 32 chars). Never the raw key, so
/// it is safe in Redis channel names.
/// </summary>
public static class SseStreamOwner
{
    public static string For(string apiKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)))[..32].ToLowerInvariant();

    public static bool Matches(string? expected, string actual) =>
        expected != null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
}

/// <summary>Single-process relay (no Redis configured, and tests sharing one instance between hosts).</summary>
public sealed class InProcessSseMessageRelay : ISseMessageRelay
{
    private readonly ConcurrentDictionary<string, Func<string, string, Task>> _subscribers = new();

    private static string Key(string sessionId, string owner) => sessionId + ":" + owner;

    public Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, Func<string, string, Task> deliver, CancellationToken cancellationToken)
    {
        var key = Key(sessionId, owner);
        _subscribers[key] = deliver;
        return Task.FromResult<IAsyncDisposable>(new Subscription(() => _subscribers.TryRemove(key, out _)));
    }

    public Task<bool> IsSessionLiveAsync(string sessionId, string owner, CancellationToken cancellationToken) =>
        Task.FromResult(_subscribers.ContainsKey(Key(sessionId, owner)));

    public async Task<bool> PublishAsync(string sessionId, string owner, string eventType, string json, CancellationToken cancellationToken)
    {
        if (!_subscribers.TryGetValue(Key(sessionId, owner), out var deliver)) return false;
        await deliver(eventType, json);
        return true;
    }

    private sealed class Subscription(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            onDispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Redis pub/sub relay over the shared multiplexer.</summary>
public sealed class RedisSseMessageRelay : ISseMessageRelay
{
    internal const string ChannelPrefix = "mcp:sse:";
    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisSseMessageRelay> _logger;

    public RedisSseMessageRelay(IConnectionMultiplexer redis, ILogger<RedisSseMessageRelay> logger)
    {
        _redis = redis;
        _logger = logger;
    }

    private static string ChannelName(string sessionId, string owner) => ChannelPrefix + sessionId + ":" + owner;

    private static RedisChannel Channel(string sessionId, string owner) => RedisChannel.Literal(ChannelName(sessionId, owner));

    public async Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, Func<string, string, Task> deliver, CancellationToken cancellationToken)
    {
        var queue = await _redis.GetSubscriber().SubscribeAsync(Channel(sessionId, owner));
        // ChannelMessageQueue delivers sequentially, so message order on the stream is preserved.
        queue.OnMessage(async message =>
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<Envelope>((string)message.Message!);
                if (envelope is not null)
                    await deliver(envelope.E, envelope.D);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to deliver relayed SSE message for session {SessionId}", sessionId);
            }
        });
        return new Subscription(queue);
    }

    public async Task<bool> IsSessionLiveAsync(string sessionId, string owner, CancellationToken cancellationToken)
    {
        // PUBSUB NUMSUB <channel> -> [channel, count]
        var result = await _redis.GetDatabase().ExecuteAsync("PUBSUB", "NUMSUB", ChannelName(sessionId, owner));
        var parts = (RedisResult[]?)result;
        return parts is { Length: >= 2 } && (long)parts[1] > 0;
    }

    public async Task<bool> PublishAsync(string sessionId, string owner, string eventType, string json, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new Envelope { E = eventType, D = json });
        var receivers = await _redis.GetSubscriber().PublishAsync(Channel(sessionId, owner), payload);
        return receivers > 0;
    }

    private sealed class Envelope
    {
        public string E { get; set; } = string.Empty;
        public string D { get; set; } = string.Empty;
    }

    private sealed class Subscription(ChannelMessageQueue queue) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await queue.UnsubscribeAsync(); }
            catch (Exception) { /* connection gone; Redis drops the subscription with it */ }
        }
    }
}
