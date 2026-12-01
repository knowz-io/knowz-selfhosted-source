using System.Diagnostics.Metrics;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;

namespace Knowz.MCP.Services.Session;

/// <summary>
/// OPS_McpDurableSessions R2 (fail closed): the shared session store (Redis) could not be reached.
/// Mapped to HTTP 503 + Retry-After by <see cref="SessionStoreUnavailableMiddleware"/>, so MCP clients
/// retry instead of treating a Redis blip as "token unknown" (401 / invalid_grant), which signed them out.
/// </summary>
public sealed class SessionStoreUnavailableException(string operation, Exception inner)
    : Exception($"MCP session store unavailable during {operation}", inner)
{
    public string Operation { get; } = operation;
}

/// <summary>
/// Shared fail-closed policy for the Redis-backed session store and OAuth state.
/// When the distributed cache is real Redis, a Redis error must not fall back to per-process memory:
/// with several MCP copies behind a round-robin router, a token written to one copy's memory is
/// unknown to the other (401), and a token read during the outage looks revoked (401 / invalid_grant).
/// The process-memory cache (no Redis configured) never throws, so it is unaffected.
/// </summary>
public static class SessionStoreFailure
{
    public const string MeterName = "Knowz.MCP.SessionStore";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> UnavailableCounter =
        Meter.CreateCounter<long>("knowz.mcp.session_store.unavailable", description: "Session store (Redis) operations that failed closed");
    private static long _unavailableTotal;

    /// <summary>Process-lifetime count of fail-closed store errors (reported on /health per copy).</summary>
    public static long UnavailableTotal => Interlocked.Read(ref _unavailableTotal);

    public static bool IsFailClosed(IDistributedCache cache) => cache is not MemoryDistributedCache;

    /// <summary>Throws <see cref="SessionStoreUnavailableException"/> when the store is Redis.</summary>
    public static void ThrowIfFailClosed(bool failClosed, Exception ex, string operation, ILogger logger)
    {
        if (!failClosed) return;
        Interlocked.Increment(ref _unavailableTotal);
        UnavailableCounter.Add(1, new KeyValuePair<string, object?>("operation", operation));
        logger.LogError(ex, "MCP session store (Redis) unavailable during {Operation}; failing closed with 503 (no in-memory fallback)", operation);
        throw new SessionStoreUnavailableException(operation, ex);
    }
}

/// <summary>Maps <see cref="SessionStoreUnavailableException"/> to 503 + Retry-After (never 401).</summary>
public sealed class SessionStoreUnavailableMiddleware(RequestDelegate next)
{
    public const int RetryAfterSeconds = 5;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (SessionStoreUnavailableException) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString();
            await context.Response.WriteAsJsonAsync(new
            {
                error = "temporarily_unavailable",
                error_description = "The MCP session store is briefly unavailable. Retry shortly; your sign-in is still valid."
            });
        }
    }
}
