using Knowz.MCP.Services.Health;
using Knowz.MCP.Services.Lifecycle;
using Knowz.MCP.Services.Session;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;

namespace Knowz.MCP.Endpoints;

public static class HealthEndpoints
{
    public static WebApplication MapHealthEndpoints(this WebApplication app)
    {
        var methods = new[] { "GET", "HEAD" };

        app.MapMethods("/health", methods, GetHealth);
        app.MapMethods("/healthz", methods, GetHealth);

        // OPS_ZeroDowntimeDeploys R17/R9: readiness for the compose healthcheck and deploy gates.
        // /health and /healthz stay liveness (always 200) for existing probes.
        app.MapMethods("/health/ready", methods, GetReadyAsync);

        return app;
    }

    private static IResult GetHealth(IMcpSessionStore sessionStore, IDistributedCache cache)
    {
        return Results.Ok(new
        {
            status = "healthy",
            mode = "proxy",
            version = "2.0.0",
            sessionStore = DescribeSessionStore(sessionStore, cache),
            fallbackSessionCount = sessionStore is RedisMcpSessionStore rs ? rs.FallbackSessionCount : -1,
            // Per copy (the router round-robins): which copy answered and how many store calls failed closed.
            instance = Environment.MachineName,
            sessionStoreUnavailableTotal = SessionStoreFailure.UnavailableTotal
        });
    }

    /// <summary>
    /// 503 only while this copy drains (stop requested). Redis being unreachable is reported as
    /// <c>status: "degraded"</c> with 200: a Redis outage hits every copy at once, and failing readiness
    /// would mark all of them not-ready together (and fail or roll back a deploy) while they can still
    /// serve API-key clients. Liveness stays on /health and /healthz.
    /// </summary>
    private static async Task<IResult> GetReadyAsync(
        McpDrainState drainState,
        ISharedStateReadinessProbe sharedState,
        CancellationToken cancellationToken)
    {
        if (drainState.IsDraining)
        {
            return Results.Json(new { status = "draining" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var store = await sharedState.CheckAsync(cancellationToken);
        return store.Ready
            ? Results.Ok(new { status = "ready", sessionStore = store.Store })
            : Results.Ok(new { status = "degraded", sessionStore = store.Store, error = store.Error });
    }

    /// <summary>
    /// "redis" only when sessions really persist in Redis. With no Redis connection string the
    /// distributed cache is process memory: tokens and sessions are lost on every restart, which
    /// signs every MCP client out after a deploy (OPS_McpDurableSessions).
    /// </summary>
    internal static string DescribeSessionStore(IMcpSessionStore sessionStore, IDistributedCache cache)
    {
        if (cache is MemoryDistributedCache) return "in-memory";
        return sessionStore is RedisMcpSessionStore redisStore && redisStore.IsRedisAvailable
            ? "redis"
            : "in-memory-fallback";
    }
}
