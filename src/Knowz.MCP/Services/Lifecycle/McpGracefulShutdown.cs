using Microsoft.Extensions.Options;

namespace Knowz.MCP.Services.Lifecycle;

/// <summary>Bound from <c>Knowz:Shutdown</c> (env <c>Knowz__Shutdown__DrainDelaySeconds</c>, ...).</summary>
public sealed class McpShutdownOptions
{
    public const string SectionName = "Knowz:Shutdown";

    /// <summary>Seconds the copy keeps accepting (with <c>Connection: close</c>) after stop starts.</summary>
    public int DrainDelaySeconds { get; set; } = 10;

    /// <summary><see cref="HostOptions.ShutdownTimeout"/>: drain delay + in-flight requests.</summary>
    public int ShutdownTimeoutSeconds { get; set; } = 90;
}

/// <summary>Process-wide "this copy is being replaced" flag read by readiness and the drain middleware.</summary>
public sealed class McpDrainState
{
    private volatile bool _draining;

    public bool IsDraining => _draining;

    public void BeginDrain() => _draining = true;
}

/// <summary>
/// OPS_ZeroDowntimeDeploys R9/R17 drain. On SIGTERM the generic host fires ApplicationStopping, then runs
/// <see cref="IHostedLifecycleService.StoppingAsync"/> for every lifecycle service before any
/// <c>StopAsync</c> (Kestrel's included). So: flag draining (readiness 503, <c>Connection: close</c>),
/// wait the drain delay while Kestrel still accepts, then let Kestrel stop listening and finish in-flight
/// requests within <see cref="HostOptions.ShutdownTimeout"/>.
/// </summary>
internal sealed class McpDrainHostedService : IHostedLifecycleService
{
    private readonly McpDrainState _state;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly McpShutdownOptions _options;
    private readonly ILogger<McpDrainHostedService> _logger;
    private CancellationTokenRegistration _stoppingRegistration;

    public McpDrainHostedService(
        McpDrainState state,
        IHostApplicationLifetime lifetime,
        IOptions<McpShutdownOptions> options,
        ILogger<McpDrainHostedService> logger)
    {
        _state = state;
        _lifetime = lifetime;
        _options = options.Value;
        _logger = logger;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // ApplicationStopping fires first on SIGTERM; flip readiness at once.
        _stoppingRegistration = _lifetime.ApplicationStopping.Register(_state.BeginDrain);
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        _state.BeginDrain();
        var delay = TimeSpan.FromSeconds(Math.Max(0, _options.DrainDelaySeconds));
        if (delay == TimeSpan.Zero) return;

        _logger.LogInformation("MCP draining: readiness 503, keeping listener open for {DrainDelay}s", delay.TotalSeconds);
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Shutdown timeout hit during the drain delay; continue stopping.
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stoppingRegistration.Dispose();
        return Task.CompletedTask;
    }

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class McpGracefulShutdownExtensions
{
    public static IServiceCollection AddMcpGracefulShutdown(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<McpShutdownOptions>().Bind(configuration.GetSection(McpShutdownOptions.SectionName));
        services.AddSingleton<McpDrainState>();
        services.AddHostedService<McpDrainHostedService>();

        var timeoutSeconds = configuration.GetValue<int?>($"{McpShutdownOptions.SectionName}:ShutdownTimeoutSeconds")
                             ?? new McpShutdownOptions().ShutdownTimeoutSeconds;
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        return services;
    }

    /// <summary>
    /// While draining, every HTTP/1.x response carries <c>Connection: close</c> so the router drops its
    /// keep-alive connections to this copy and retries the next request on the other copy.
    /// </summary>
    public static IApplicationBuilder UseMcpDrainConnectionClose(this IApplicationBuilder app)
    {
        var state = app.ApplicationServices.GetRequiredService<McpDrainState>();
        return app.Use(async (context, next) =>
        {
            if (HttpProtocol.IsHttp11(context.Request.Protocol) || HttpProtocol.IsHttp10(context.Request.Protocol))
            {
                context.Response.OnStarting(() =>
                {
                    if (state.IsDraining)
                        context.Response.Headers.Connection = "close";
                    return Task.CompletedTask;
                });
            }
            await next();
        });
    }
}
