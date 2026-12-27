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
/// <summary>
/// Immutable session security metadata persisted alongside a cross-copy SSE subscription so
/// any MCP copy receiving <c>POST /message</c> enforces the original <c>?vaultId=</c> sandbox.
/// </summary>
public sealed record SseSessionMetadata(string Owner, string? SandboxVaultId);

public interface ISseMessageRelay
{
    /// <summary>Called by the copy holding the stream; dispose to stop receiving.</summary>
    Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, Func<string, string, Task> deliver, CancellationToken cancellationToken);

    /// <summary>Called by the copy holding the stream, persisting immutable sandbox metadata alongside the subscription.</summary>
    Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, string? sandboxVaultId, Func<string, string, Task> deliver, CancellationToken cancellationToken)
        => SubscribeAsync(sessionId, owner, deliver, cancellationToken);

    /// <summary>True when some copy holds a stream for <paramref name="sessionId"/> owned by <paramref name="owner"/>.</summary>
    Task<bool> IsSessionLiveAsync(string sessionId, string owner, CancellationToken cancellationToken);

    /// <summary>Loads persisted session metadata for a remote stream; null if missing or owner does not match.</summary>
    Task<SseSessionMetadata?> GetSessionMetadataAsync(string sessionId, string owner, CancellationToken cancellationToken)
        => Task.FromResult<SseSessionMetadata?>(null);

    /// <summary>Refreshes TTL on persisted session metadata while the SSE stream remains open.</summary>
    Task RefreshSessionMetadataAsync(string sessionId, string owner, string? sandboxVaultId, CancellationToken cancellationToken)
        => Task.CompletedTask;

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
    private readonly ConcurrentDictionary<string, (Func<string, string, Task> Deliver, SseSessionMetadata Metadata)> _subscribers = new();

    private static string Key(string sessionId, string owner) => sessionId + ":" + owner;

    private static string? NormalizeSandbox(string? sandboxVaultId) =>
        string.IsNullOrWhiteSpace(sandboxVaultId) ? null : sandboxVaultId.Trim();

    public Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, Func<string, string, Task> deliver, CancellationToken cancellationToken)
        => SubscribeAsync(sessionId, owner, sandboxVaultId: null, deliver, cancellationToken);

    public Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, string? sandboxVaultId, Func<string, string, Task> deliver, CancellationToken cancellationToken)
    {
        var key = Key(sessionId, owner);
        _subscribers[key] = (deliver, new SseSessionMetadata(owner, NormalizeSandbox(sandboxVaultId)));
        return Task.FromResult<IAsyncDisposable>(new Subscription(() => _subscribers.TryRemove(key, out _)));
    }

    public Task<bool> IsSessionLiveAsync(string sessionId, string owner, CancellationToken cancellationToken) =>
        Task.FromResult(_subscribers.ContainsKey(Key(sessionId, owner)));

    public Task<SseSessionMetadata?> GetSessionMetadataAsync(string sessionId, string owner, CancellationToken cancellationToken)
    {
        if (!_subscribers.TryGetValue(Key(sessionId, owner), out var entry)
            || !SseStreamOwner.Matches(entry.Metadata.Owner, owner))
        {
            return Task.FromResult<SseSessionMetadata?>(null);
        }

        return Task.FromResult<SseSessionMetadata?>(entry.Metadata);
    }

    public Task RefreshSessionMetadataAsync(string sessionId, string owner, string? sandboxVaultId, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public async Task<bool> PublishAsync(string sessionId, string owner, string eventType, string json, CancellationToken cancellationToken)
    {
        if (!_subscribers.TryGetValue(Key(sessionId, owner), out var entry)) return false;
        await entry.Deliver(eventType, json);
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
    internal const string MetadataKeyPrefix = "mcp:sse:meta:";
    internal static readonly TimeSpan MetadataTtl = TimeSpan.FromMinutes(10);

    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisSseMessageRelay> _logger;

    public RedisSseMessageRelay(IConnectionMultiplexer redis, ILogger<RedisSseMessageRelay> logger)
    {
        _redis = redis;
        _logger = logger;
    }

    private static string ChannelName(string sessionId, string owner) => ChannelPrefix + sessionId + ":" + owner;

    internal static string MetadataKey(string sessionId) => MetadataKeyPrefix + sessionId;

    private static RedisChannel Channel(string sessionId, string owner) => RedisChannel.Literal(ChannelName(sessionId, owner));

    private static string SerializeMetadata(string owner, string? sandboxVaultId) =>
        JsonSerializer.Serialize(new SseSessionMetadata(
            owner,
            string.IsNullOrWhiteSpace(sandboxVaultId) ? null : sandboxVaultId.Trim()));

    public Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, Func<string, string, Task> deliver, CancellationToken cancellationToken)
        => SubscribeAsync(sessionId, owner, sandboxVaultId: null, deliver, cancellationToken);

    public async Task<IAsyncDisposable> SubscribeAsync(string sessionId, string owner, string? sandboxVaultId, Func<string, string, Task> deliver, CancellationToken cancellationToken)
    {
        var metadataKey = MetadataKey(sessionId);
        var db = _redis.GetDatabase();
        var written = await db.StringSetAsync(metadataKey, SerializeMetadata(owner, sandboxVaultId), MetadataTtl);
        if (!written)
        {
            throw new InvalidOperationException("Failed to persist SSE session metadata in Redis.");
        }

        ChannelMessageQueue queue;
        try
        {
            queue = await _redis.GetSubscriber().SubscribeAsync(Channel(sessionId, owner));
        }
        catch
        {
            try { await db.KeyDeleteAsync(metadataKey); } catch { /* best effort */ }
            throw;
        }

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
                _logger.LogWarning(ex, "Failed to deliver relayed SSE message");
            }
        });
        return new Subscription(queue, db, metadataKey);
    }

    public async Task<bool> IsSessionLiveAsync(string sessionId, string owner, CancellationToken cancellationToken)
    {
        // PUBSUB NUMSUB <channel> -> [channel, count]
        var result = await _redis.GetDatabase().ExecuteAsync("PUBSUB", "NUMSUB", ChannelName(sessionId, owner));
        var parts = (RedisResult[]?)result;
        return parts is { Length: >= 2 } && (long)parts[1] > 0;
    }

    public async Task<SseSessionMetadata?> GetSessionMetadataAsync(string sessionId, string owner, CancellationToken cancellationToken)
    {
        var raw = await _redis.GetDatabase().StringGetAsync(MetadataKey(sessionId));
        if (!raw.HasValue || raw.IsNullOrEmpty)
        {
            return null;
        }

        try
        {
            var metadata = JsonSerializer.Deserialize<SseSessionMetadata>((string)raw!);
            if (metadata is null || !SseStreamOwner.Matches(metadata.Owner, owner))
            {
                return null;
            }

            return metadata;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Corrupt SSE session metadata in Redis; failing closed");
            return null;
        }
    }

    public async Task RefreshSessionMetadataAsync(string sessionId, string owner, string? sandboxVaultId, CancellationToken cancellationToken)
    {
        await _redis.GetDatabase().StringSetAsync(
            MetadataKey(sessionId),
            SerializeMetadata(owner, sandboxVaultId),
            MetadataTtl);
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

    private sealed class Subscription(ChannelMessageQueue queue, IDatabase db, string metadataKey) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await queue.UnsubscribeAsync(); }
            catch (Exception) { /* connection gone; Redis drops the subscription with it */ }

            try { await db.KeyDeleteAsync(metadataKey); }
            catch (Exception) { /* best-effort cleanup; TTL expires the key */ }
        }
    }
}
