using StackExchange.Redis;

namespace Knowz.MCP.Middleware;

/// <summary>One expiring hash per route family. Once the global budget is used, new source fields cannot be created.</summary>
internal sealed class McpIngressBudget
{
    private const int WindowSeconds = 60;
    private const string Consume = """
        local total = tonumber(redis.call('HGET', KEYS[1], 'total') or '0')
        local source = tonumber(redis.call('HGET', KEYS[1], ARGV[1]) or '0')
        if total >= tonumber(ARGV[3]) or source >= tonumber(ARGV[2]) then
            return math.max(1, redis.call('TTL', KEYS[1]))
        end
        redis.call('HINCRBY', KEYS[1], 'total', 1)
        redis.call('HINCRBY', KEYS[1], ARGV[1], 1)
        if total == 0 then redis.call('EXPIRE', KEYS[1], ARGV[4]) end
        return 0
        """;

    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _clock;
    private readonly Window _oauth;
    private readonly Window _transport;
    private readonly Window _credential;
    private readonly ILogger<McpIngressBudget>? _logger;
    private long _retryRedisAt;

    public McpIngressBudget(IConfiguration config, IConnectionMultiplexer? redis = null, TimeProvider? clock = null, ILogger<McpIngressBudget>? logger = null)
    {
        _redis = redis;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _oauth = new Window(Limit("OAuthPerMinute", 60), Limit("OAuthGlobalPerMinute", 1200));
        _transport = new Window(Limit("TransportPerMinute", 1200), Limit("TransportGlobalPerMinute", 12000));

        _credential = new Window(Limit("CredentialPerMinute", 600), _transport.TotalLimit);

        int Limit(string name, int fallback)
        {
            var key = "MCP:Ingress:" + name;
            var value = config.GetValue(key, fallback);
            return value is >= 1 and <= 1000000 ? value
                : throw new InvalidOperationException(key + " must be between 1 and 1000000.");
        }
    }

    public async ValueTask<int> RetryAfterAsync(string category, string source, CancellationToken cancellation = default)
    {
        var window = category switch
        {
            "oauth" => _oauth,
            "transport" => _transport,
            "credential" => _credential,
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };
        var now = _clock.GetUtcNow();
        if (_redis != null && now.UtcTicks >= Interlocked.Read(ref _retryRedisAt))
        {
            try
            {
                var retry = await _redis.GetDatabase().ScriptEvaluateAsync(Consume,
                    [(RedisKey)("knowz:mcp:ingress:v1:" + category)],
                    [(RedisValue)source, window.SourceLimit, window.TotalLimit, WindowSeconds])
                    .WaitAsync(TimeSpan.FromMilliseconds(500), cancellation);
                Interlocked.Exchange(ref _retryRedisAt, 0);
                return (int)retry;
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                if (Interlocked.Exchange(ref _retryRedisAt, now.AddSeconds(2).UtcTicks) == 0)
                    _logger?.LogWarning("MCP shared request budget unavailable; using bounded per-process requests until recovery.");
            }
        }

        // The service deliberately still serves direct API-key clients when shared
        // sessions are unavailable. Only the admission counters degrade to one window per copy.
        return window.Consume(now, source);
    }

    private sealed class Window(int sourceLimit, int totalLimit)
    {
        public int SourceLimit { get; } = sourceLimit;
        public int TotalLimit { get; } = totalLimit;

        private readonly Dictionary<string, int> _sources = new(StringComparer.Ordinal);
        private DateTimeOffset _end;
        private int _total;

        public int Consume(DateTimeOffset now, string source)
        {
            lock (_sources)
            {
                if (now >= _end)
                {
                    _sources.Clear();
                    _end = now.AddSeconds(WindowSeconds);
                    _total = 0;
                }
                var count = _sources.GetValueOrDefault(source);
                if (_total >= TotalLimit || count >= SourceLimit)
                    return Math.Max(1, (int)Math.Ceiling((_end - now).TotalSeconds));
                _sources[source] = count + 1;
                _total++;
                return 0;
            }
        }
    }
}
