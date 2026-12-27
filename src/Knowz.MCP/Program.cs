using Knowz.MCP.Config;
using Knowz.MCP.Endpoints;
using Knowz.MCP.Middleware;
using Knowz.MCP.Services;
using Knowz.MCP.Services.Session;
using Knowz.MCP.Services.Health;
using Knowz.MCP.Services.Lifecycle;
using Knowz.MCP.Tools;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.Extensibility;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
    McpRequestBodyLimits.Configure(options, builder.Configuration));

// Load optional local settings (gitignored, for development secrets)
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// Add Application Insights
builder.Services.AddApplicationInsightsTelemetry();

// Tag App Insights telemetry with a stable cloud role name so MCP is
// distinguishable from API/Functions in cross-service views. MCP does not
// reference Knowz.Infrastructure (where the shared CloudRoleNameInitializer
// lives), so a tiny local initializer is registered here instead.
builder.Services.AddSingleton<ITelemetryInitializer, KnowzMcpRoleNameInitializer>();

// Add Sentry (optional - empty DSN disables Sentry)
builder.WebHost.UseSentry(options =>
    McpSentryOptions.Configure(options, builder.Configuration, builder.Environment, typeof(Program).Assembly));

// Add HttpContextAccessor for tool access to API key
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<McpIngressBudget>();

var mcpApiTimeoutSeconds = builder.Configuration.GetValue<int?>("MCP_API_TIMEOUT_SECONDS")
                           ?? builder.Configuration.GetValue<int?>("MCP:ApiTimeoutSeconds")
                           ?? 300;
mcpApiTimeoutSeconds = Math.Clamp(mcpApiTimeoutSeconds, 30, 600);

// Add services
builder.Services.AddHttpClient("McpApiClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(mcpApiTimeoutSeconds);
    client.DefaultRequestHeaders.Add("User-Agent", "Knowz-MCP-Server");
});

builder.Services.AddSingleton<ISseConnectionManager, SseConnectionManager>();
builder.Services.AddSingleton<IOAuthService, OAuthService>();
builder.Services.AddSingleton<IMcpSSOService, McpSSOService>();

// Redis-backed session store (falls back to in-memory if Redis unavailable).
// Matches the API/Infrastructure pattern: env var `Redis__ConnectionString` is
// translated to `Redis:ConnectionString` by ASP.NET Core config; the literal
// underscore-form lookup is kept as a final safety net for legacy local configs.
var redisConnection = builder.Configuration["Redis:ConnectionString"]
                      ?? builder.Configuration["ConnectionStrings:Redis"]
                      ?? builder.Configuration["Redis__ConnectionString"];
if (!string.IsNullOrWhiteSpace(redisConnection))
{
    builder.Services.AddStackExchangeRedisCache(options =>
    {
        options.Configuration = redisConnection;
        options.InstanceName = "mcp:";
    });
    builder.Services.AddSingleton<IMcpSessionStore, RedisMcpSessionStore>();
}
else
{
    builder.Services.AddDistributedMemoryCache();
    builder.Services.AddSingleton<IMcpSessionStore, RedisMcpSessionStore>();
}

// OPS_ZeroDowntimeDeploys R17: production runs two MCP copies. With Redis, one multiplexer per copy
// serves the distributed cache (OAuth, sessions, SSO state), the legacy-SSE relay and the readiness
// probe. AbortOnConnectFail=false: a copy starts while Redis is down and reports not-ready instead.
if (!string.IsNullOrWhiteSpace(redisConnection))
{
    var redisOptions = ConfigurationOptions.Parse(redisConnection);
    redisOptions.AbortOnConnectFail = false;
    builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisOptions));
    builder.Services.AddOptions<RedisCacheOptions>().Configure<IServiceProvider>((options, sp) =>
        options.ConnectionMultiplexerFactory = () => Task.FromResult(sp.GetRequiredService<IConnectionMultiplexer>()));
    builder.Services.AddSingleton<ISharedStateReadinessProbe, RedisSharedStateReadinessProbe>();
    builder.Services.AddSingleton<ISseMessageRelay, RedisSseMessageRelay>();
}
else
{
    builder.Services.AddSingleton<ISharedStateReadinessProbe, InMemorySharedStateReadinessProbe>();
    builder.Services.AddSingleton<ISseMessageRelay, InProcessSseMessageRelay>();
}

// OPS_ZeroDowntimeDeploys R9/R17: drain on SIGTERM (readiness 503, Knowz:Shutdown:DrainDelaySeconds with
// Connection: close, ShutdownTimeout 90 s so in-flight tool calls finish).
builder.Services.AddMcpGracefulShutdown(builder.Configuration);

builder.Services.AddSingleton<IActiveSessionTracker, ActiveSessionTracker>();
builder.Services.AddHostedService<SessionCleanupBackgroundService>();

// Register proxy backend services
builder.Services.AddMcpBackend(builder.Configuration);

// Register SDK tools
builder.Services.AddScoped<KnowzProxyTools>();

var toolsListTtl = McpProtocolSetup.ResolveToolsListTtl(builder.Configuration);

// Add MCP Server with HTTP Transport using official SDK
builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "knowz-mcp",
            Version = "2.0.0"
        };
    })
    // Session mode, idle timeout and the per-request session handler: Config/McpTransportSetup.cs
    .WithHttpTransport(McpTransportSetup.Configure)
    .WithTools<KnowzProxyTools>()
    // MCP_SkillsExtension (SEP-2640): serve embedded Knowz playbooks over io.modelcontextprotocol/skills
    // with deterministic ordering and 2026-07-28 private cache hints matching tools/list.
    .AddKnowzMcpSkills(builder.Configuration, toolsListTtl)
    // MCP_Protocol_2026_07_28: deterministic tools/list order for every revision, plus a private cache hint
    // (ttlMs / cacheScope) for 2026-07-28 clients so they stop re-listing before every turn.
    .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (request, cancellationToken) =>
        McpProtocolSetup.ApplyToolsListPolicy(
            await next(request, cancellationToken),
            request.JsonRpcRequest.Context?.ProtocolVersion,
            toolsListTtl)));

// One source of tool text (ToolText/mcp-tool-text.json): the code graph tools take their description and
// parameter text from the embedded file, in the variant MCP:ToolTextVariant names (default: the file's own).
// Every backend mode; registered before the self-hosted filter, which hides those tools.
builder.Services.AddMcpToolText(builder.Configuration);

// MCP_SelfHostedToolContract R1/R3: in self-hosted mode the advertised tool list is filtered to
// what Knowz.SelfHosted.API can actually run, and three descriptions are replaced with SH-true
// text. Registered AFTER AddMcpServer/WithTools so the SDK's own options setup has already
// populated ToolCollection, and it mutates that collection because McpServerHandlers.ListToolsHandler
// AUGMENTS the collection (it cannot remove) - WithListToolsHandler is deliberately NOT used here.
// Inert in proxy mode: api.knowz.io ships this same binary and must keep all 36 tools.
builder.Services.AddSelfHostedToolVisibility(builder.Configuration);

// Add CORS
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(
            "https://knowz.io", "https://dev.knowz.io",
            "https://mcp.knowz.io", "https://mcp.dev.knowz.io",
            "https://knowz.cloud", "https://app.knowz.cloud", "https://mcp.knowz.cloud",
            "https://app.knowz.io", "https://knowzai.com", "https://app.knowzai.com",
            "http://localhost:3000", "http://localhost:5173", "http://localhost:8080"
        ).AllowAnyMethod().AllowAnyHeader().AllowCredentials();
    });
});

var app = builder.Build();

if (string.IsNullOrWhiteSpace(redisConnection))
{
    // OPS_McpDurableSessions: without Redis, OAuth refresh tokens and sessions die with the process.
    app.Logger.LogWarning(
        "No Redis connection string (Redis__ConnectionString): MCP OAuth tokens and sessions are held in memory " +
        "and every client must sign in again after a restart.");
}

// While draining, every response carries Connection: close so the router moves to the other copy.
app.UseMcpDrainConnectionClose();

app.UseMiddleware<McpIngressMiddleware>();
app.UseCors();

// OPS_McpDurableSessions R2: a Redis error in the session/OAuth store answers 503 + Retry-After, never 401.
app.UseMiddleware<SessionStoreUnavailableMiddleware>();

// Auth middleware extracts API key and stores in HttpContext.Items["ApiKey"]
app.UseMiddleware<McpAuthMiddleware>();
app.Use(McpIngressMiddleware.LimitResolvedCredentialAsync);

// Defensive: ensure Mcp-Session-Id is in response headers (the stateless SDK never sets it).
app.UseMcpSessionIdEcho();

// Map MCP endpoint using official SDK (replaces manual JSON-RPC handling)
app.MapMcp("/mcp");

// Map endpoints from organized endpoint classes
app.MapHealthEndpoints();
app.MapOAuthEndpoints();
app.MapOpenAiAppsChallengeEndpoints();
app.MapLegacySseEndpoints();

app.Run();

/// <summary>
/// Sets a stable Application Insights cloud role name for the MCP server so its
/// telemetry is filterable separately from the API and Functions roles. MCP does
/// not reference Knowz.Infrastructure, so this small local initializer stands in
/// for the shared CloudRoleNameInitializer.
/// </summary>
internal sealed class KnowzMcpRoleNameInitializer : ITelemetryInitializer
{
    public void Initialize(ITelemetry telemetry)
    {
        telemetry.Context.Cloud.RoleName = "knowz-mcp";
    }
}

public static class McpRequestBodyLimits
{
    public const long DefaultMaxRequestBodyBytes = 64L * 1024 * 1024;

    public static void Configure(
        Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions options,
        IConfiguration configuration)
    {
        options.Limits.MaxRequestBodySize =
            configuration.GetValue<long?>("MCP_MAX_REQUEST_BODY_BYTES") ?? DefaultMaxRequestBodyBytes;
    }
}

public static class McpSentryOptions
{
    public const double DefaultTracesSampleRate = 0.25;

    public static string? ResolveRelease(IConfiguration configuration, System.Reflection.Assembly assembly)
    {
        var configured = configuration["Sentry:Release"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        var informational = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational.Trim();
        }

        return assembly.GetName().Version?.ToString();
    }

    public static double ResolveTracesSampleRate(IConfiguration configuration)
    {
        var raw = configuration["Sentry:TracesSampleRate"];
        if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed)
            && !double.IsInfinity(parsed))
        {
            return Math.Clamp(parsed, 0.0, 1.0);
        }

        return DefaultTracesSampleRate;
    }

    public static void Configure(
        Sentry.AspNetCore.SentryAspNetCoreOptions options,
        IConfiguration configuration,
        IHostEnvironment environment,
        System.Reflection.Assembly assembly)
    {
        options.Dsn = configuration["Sentry:Dsn"] ?? "";
        var configuredEnv = configuration["Sentry:Environment"];
        options.Environment = !string.IsNullOrWhiteSpace(configuredEnv)
            ? configuredEnv.Trim()
            : environment.EnvironmentName;
        options.Release = ResolveRelease(configuration, assembly);
        options.TracesSampleRate = ResolveTracesSampleRate(configuration);

        if (Enum.TryParse<LogLevel>(configuration["Sentry:MinimumEventLevel"], ignoreCase: true, out var minEventLevel))
        {
            options.MinimumEventLevel = minEventLevel;
        }
        if (Enum.TryParse<LogLevel>(configuration["Sentry:MinimumBreadcrumbLevel"], ignoreCase: true, out var minBreadcrumbLevel))
        {
            options.MinimumBreadcrumbLevel = minBreadcrumbLevel;
        }
        if (int.TryParse(configuration["Sentry:MaxBreadcrumbs"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var maxBreadcrumbs)
            && maxBreadcrumbs > 0)
        {
            options.MaxBreadcrumbs = maxBreadcrumbs;
        }
    }
}
