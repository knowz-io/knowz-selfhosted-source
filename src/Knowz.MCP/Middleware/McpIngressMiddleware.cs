using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Knowz.MCP.Middleware;

internal sealed class McpIngressMiddleware
{
    private static readonly object FormRedirect = new();
    private readonly RequestDelegate _next;
    private readonly IPAddress? _trustedProxy;

    public McpIngressMiddleware(RequestDelegate next, IConfiguration configuration)
    {
        _next = next;
        var configured = configuration["MCP:Ingress:TrustedProxy"];
        if (!string.IsNullOrWhiteSpace(configured) && !IPAddress.TryParse(configured, out _trustedProxy))
            throw new InvalidOperationException("MCP:Ingress:TrustedProxy must be a single IP address.");
    }

    public async Task InvokeAsync(HttpContext context, McpIngressBudget budget)
    {
        context.Response.OnStarting(static state =>
        {
            var http = (HttpContext)state;
            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            if (http.Request.Path.StartsWithSegments("/oauth") || http.Response.StatusCode >= 400)
            {
                headers.CacheControl = "no-store";
                // Chromium also checks form-action on the OAuth POST's redirect to the client.
                var destination = http.Items.TryGetValue(FormRedirect, out var allowed) ? " " + allowed : "";
                headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; " +
                    "form-action 'self'" + destination + "; style-src 'unsafe-inline'; img-src 'self' data:";
            }
            return Task.CompletedTask;
        }, context);

        var category = Category(context.Request.Path, context.Request.Method);
        if (category != null)
        {
            var retry = await budget.RetryAfterAsync(category, SourceKey(context), context.RequestAborted);
            if (retry > 0)
            {
                await RespondAsync(context, StatusCodes.Status429TooManyRequests, retry, "rate_limited");
                return;
            }
        }
        await _next(context);
    }

    internal static async Task LimitResolvedCredentialAsync(HttpContext context, RequestDelegate next)
    {
        if (Category(context.Request.Path, context.Request.Method) == "transport" &&
            context.Items["ApiKey"] is string credential)
        {
            // OAuth tokens and verified session credentials resolve to the same API key.
            // Raw key candidates also consume this budget; the independent source/global
            // budget has already been checked before any credential or session lookup.
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));
            var budget = context.RequestServices.GetRequiredService<McpIngressBudget>();
            var retry = await budget.RetryAfterAsync("credential", digest, context.RequestAborted);
            if (retry > 0)
            {
                await RespondAsync(context, StatusCodes.Status429TooManyRequests, retry, "rate_limited");
                return;
            }
        }
        await next(context);
    }

    // Call only after the OAuth redirect policy has accepted the URI (or it has been
    // loaded from the stored, already validated authorization request). No path, query
    // or fragment is included in the header.
    internal static void AllowValidatedFormRedirect(HttpContext context, string redirectUri)
    {
        var uri = new Uri(redirectUri, UriKind.Absolute);
        context.Items[FormRedirect] = uri.Scheme is "http" or "https"
            ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : uri.Scheme + ":";
    }

    internal static string? Category(PathString path, string method)
    {
        if (HttpMethods.IsOptions(method)) return null;
        if (path.StartsWithSegments("/oauth")) return "oauth";
        return path.StartsWithSegments("/mcp") || path.StartsWithSegments("/sse") ||
            path.StartsWithSegments("/message") ? "transport" : null;
    }

    internal string SourceKey(HttpContext context)
    {
        var peer = context.Connection.RemoteIpAddress?.MapToIPv6();
        var address = peer;
        if (peer != null && peer.Equals(_trustedProxy?.MapToIPv6()))
        {
            var forwarded = context.Request.Headers["X-Forwarded-For"];
            if (forwarded.Count == 1 && IPAddress.TryParse(forwarded[0], out var candidate))
                address = candidate.MapToIPv6();
        }
        // A bounded family is shared by requests for which no socket address is available.
        return address == null ? "unknown" :
            Convert.ToHexString(SHA256.HashData(address.GetAddressBytes()));
    }

    private static Task RespondAsync(HttpContext context, int status, int retry, string code)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        return context.Response.WriteAsJsonAsync(new { error = code }, context.RequestAborted);
    }
}
