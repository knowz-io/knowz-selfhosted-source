using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Validators;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Outbound HTTPS client for the Knowz Cloud Share Relay API (<c>/api/v1/cloud-relay/shares</c>).
/// Reuses <see cref="IUrlValidator"/> (SSRF allowlist + HTTPS + private/metadata guards) and
/// the hardened <c>KnowzPlatformSync</c> named <see cref="HttpClient"/> (30s timeout, no redirects).
/// Authenticates via <c>X-Api-Key</c>, matching <see cref="PlatformSyncClient"/>.
/// </summary>
public sealed class CloudShareRelayClient : ICloudShareRelayClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IUrlValidator _urlValidator;
    private readonly ILogger<CloudShareRelayClient> _logger;

    private const string ContributionFileHeader = "X-Knowz-Contribution-File";
    // Above the 25 MB a visitor may send, because the relay stores images after re-encoding them.
    private const int MaxContributionFileBytes = 50 * 1024 * 1024;
    private static readonly TimeSpan FileTransferTimeout = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions OutboundJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions InboundJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
            new PlatformSyncClient.UtcDateTimeJsonConverter(),
            new PlatformSyncClient.UtcNullableDateTimeJsonConverter(),
        }
    };

    public CloudShareRelayClient(
        IHttpClientFactory httpClientFactory,
        IUrlValidator urlValidator,
        ILogger<CloudShareRelayClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _urlValidator = urlValidator;
        _logger = logger;
    }

    public async Task<CloudRelayShareDto> CreateShareAsync(
        string platformUrl,
        string apiKey,
        CloudRelayCreateSharePayload payload,
        CancellationToken ct = default)
    {
        using var client = CreateValidatedClient(platformUrl, apiKey);
        using var response = await SendAsync(
            client,
            () => new HttpRequestMessage(HttpMethod.Post, "/api/v1/cloud-relay/shares")
            {
                Content = JsonContent.Create(payload, options: OutboundJsonOptions)
            },
            "/api/v1/cloud-relay/shares",
            ct);

        var envelope = await ReadEnvelopeAsync<CloudRelayShareWire>(response, ct);
        var wire = envelope?.Data;
        if (wire is null || string.IsNullOrWhiteSpace(wire.ShortCode) || string.IsNullOrWhiteSpace(wire.ShareUrl))
        {
            throw new CloudShareRelayException(
                CloudShareRelayErrorKind.UpstreamUnavailable,
                "Knowz Cloud returned an incomplete share response.");
        }

        return MapShare(wire);
    }

    public async Task<List<CloudRelayShareDto>> ListSharesAsync(
        string platformUrl,
        string apiKey,
        CancellationToken ct = default)
    {
        using var client = CreateValidatedClient(platformUrl, apiKey);
        using var response = await SendAsync(
            client,
            () => new HttpRequestMessage(HttpMethod.Get, "/api/v1/cloud-relay/shares"),
            "/api/v1/cloud-relay/shares",
            ct);

        var envelope = await ReadEnvelopeAsync<List<CloudRelayShareWire>>(response, ct);
        var raw = envelope?.Data ?? [];
        var shares = new List<CloudRelayShareDto>(raw.Count);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item.ShortCode) || string.IsNullOrWhiteSpace(item.ShareUrl))
                continue;
            shares.Add(MapShare(item));
        }

        return shares;
    }

    public async Task DeactivateShareAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        CancellationToken ct = default)
    {
        var path = $"/api/v1/cloud-relay/shares/{Uri.EscapeDataString(ValidateShortCode(shortCode))}";
        using var client = CreateValidatedClient(platformUrl, apiKey);
        using var response = await SendAsync(
            client,
            () => new HttpRequestMessage(HttpMethod.Patch, path)
            {
                Content = JsonContent.Create(new { isActive = false }, options: OutboundJsonOptions)
            },
            path,
            ct);
    }

    public async Task DeleteShareAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        CancellationToken ct = default)
    {
        var validatedCode = ValidateShortCode(shortCode);
        var path = $"/api/v1/cloud-relay/shares/{Uri.EscapeDataString(validatedCode)}";

        using var client = CreateValidatedClient(platformUrl, apiKey);
        using var response = await SendAsync(
            client,
            () => new HttpRequestMessage(HttpMethod.Delete, path),
            path,
            ct);
    }

    public async Task<List<CloudRelayContributionDto>> ListContributionsAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        CancellationToken ct = default)
    {
        var validatedCode = ValidateShortCode(shortCode);
        var path = $"/api/v1/cloud-relay/shares/{Uri.EscapeDataString(validatedCode)}/contributions";

        using var client = CreateValidatedClient(platformUrl, apiKey);
        using var response = await SendAsync(
            client,
            () => new HttpRequestMessage(HttpMethod.Get, path),
            path,
            ct);

        var envelope = await ReadEnvelopeAsync<List<CloudRelayContributionWire>>(response, ct);
        var raw = envelope?.Data ?? [];
        var contributions = new List<CloudRelayContributionDto>(raw.Count);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
                continue;

            contributions.Add(new CloudRelayContributionDto(
                Id: item.Id.Trim(),
                ShortCode: string.IsNullOrWhiteSpace(item.ShortCode) ? validatedCode : item.ShortCode.Trim(),
                Kind: string.IsNullOrWhiteSpace(item.Kind) ? "comment" : item.Kind.Trim(),
                AuthorName: CapString(item.AuthorName, 200),
                AuthorContact: CapString(item.AuthorContact, 200),
                Content: CapString(item.Content, 50_000),
                CreatedAt: item.CreatedAt ?? DateTime.UtcNow,
                Status: CapString(item.Status, 64),
                FileName: CapString(item.FileName, 500),
                ContentType: CapString(item.ContentType, 200)));
        }

        return contributions;
    }

    public async Task<Stream?> DownloadContributionFileAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        string contributionId,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(contributionId, out var id))
            return null;

        var validatedCode = ValidateShortCode(shortCode);
        var path = $"/api/v1/cloud-relay/shares/{Uri.EscapeDataString(validatedCode)}/contributions/{id}/file";

        using var client = CreateValidatedClient(platformUrl, apiKey);
        // The client's own timeout ends with the headers, so that a slow connection can still bring a large file home.
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        transfer.CancelAfter(FileTransferTimeout);
        using var response = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get, path), path, transfer.Token);
        // A range's Content-Length can match its body exactly. Never acknowledge it as a complete file.
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range")
            || response.Content.Headers.ContentLength is 0 or > MaxContributionFileBytes)
            return null;

        // Something in between can answer 200 with a page of its own. Only the relay sets this header.
        if (!response.Headers.TryGetValues(ContributionFileHeader, out var marker) || !marker.Contains(id.ToString("N")))
            return null;

        await using var body = await response.Content.ReadAsStreamAsync(transfer.Token);
        var content = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, transfer.Token)) > 0 && content.Length <= MaxContributionFileBytes)
            content.Write(chunk, 0, read);

        if (content.Length is > 0 and <= MaxContributionFileBytes
            && content.Length == (response.Content.Headers.ContentLength ?? content.Length))
        {
            content.Position = 0;
            return content;
        }

        await content.DisposeAsync();
        return null;
    }

    public async Task AckContributionsAsync(
        string platformUrl,
        string apiKey,
        string shortCode,
        IReadOnlyList<string> contributionIds,
        IReadOnlyList<string> storedFileIds,
        CancellationToken ct = default)
    {
        if (contributionIds.Count == 0)
            return;

        var validatedCode = ValidateShortCode(shortCode);
        var path = $"/api/v1/cloud-relay/shares/{Uri.EscapeDataString(validatedCode)}/contributions/ack";

        using var client = CreateValidatedClient(platformUrl, apiKey);
        using var response = await SendAsync(
            client,
            () => new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(new { contributionIds, storedFileIds }, options: OutboundJsonOptions)
            },
            path,
            ct);
    }

    private HttpClient CreateValidatedClient(string platformUrl, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(platformUrl) || string.IsNullOrWhiteSpace(apiKey))
        {
            throw new CloudShareRelayException(
                CloudShareRelayErrorKind.NotConfigured,
                "Knowz Cloud destination is not configured.");
        }

        var validation = _urlValidator.ValidatePlatformUrl(platformUrl);
        if (!validation.IsValid)
        {
            throw new CloudShareRelayException(
                CloudShareRelayErrorKind.InvalidUrl,
                validation.ErrorMessage ?? "Destination URL is not allowed.");
        }

        var client = _httpClientFactory.CreateClient(PlatformSyncCredentialResolver.HttpClientName);
        client.BaseAddress = new Uri(platformUrl.Trim().TrimEnd('/'));
        if (client.DefaultRequestHeaders.Contains("X-Api-Key"))
            client.DefaultRequestHeaders.Remove("X-Api-Key");
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    private static string ValidateShortCode(string shortCode)
    {
        if (!CloudShareMetadata.IsValidShortCode(shortCode))
        {
            throw new CloudShareRelayException(
                CloudShareRelayErrorKind.InvalidRequest,
                "Invalid share short code.");
        }

        return shortCode.Trim();
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        Func<HttpRequestMessage> buildRequest,
        string path,
        CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            using var req = buildRequest();
            response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Knowz Cloud share relay request timed out for {Path}", path);
            throw new CloudShareRelayException(
                CloudShareRelayErrorKind.UpstreamUnavailable,
                "Timed out contacting Knowz Cloud Share Relay.",
                ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Knowz Cloud share relay request failed for {Path}", path);
            throw new CloudShareRelayException(
                CloudShareRelayErrorKind.UpstreamUnavailable,
                "Could not reach Knowz Cloud Share Relay.",
                ex);
        }

        if (response.IsSuccessStatusCode)
            return response;

        var statusCode = response.StatusCode;
        _logger.LogWarning(
            "Knowz Cloud share relay returned HTTP {StatusCode} for {Path}",
            (int)statusCode,
            path);

        string? safeBadRequestMessage = null;
        if (statusCode == HttpStatusCode.BadRequest)
        {
            safeBadRequestMessage = await TryReadSafeErrorMessageAsync(response, ct);
        }

        response.Dispose();

        throw statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new CloudShareRelayException(
                CloudShareRelayErrorKind.Unauthorized,
                "Knowz Cloud rejected the destination API key. Check your connection in Destinations."),
            HttpStatusCode.BadRequest => new CloudShareRelayException(
                CloudShareRelayErrorKind.InvalidRequest,
                safeBadRequestMessage ?? "Knowz Cloud rejected the share request."),
            HttpStatusCode.NotFound => new CloudShareRelayException(
                CloudShareRelayErrorKind.NotFound,
                "Shared link was not found on Knowz Cloud."),
            HttpStatusCode.TooManyRequests => new CloudShareRelayException(
                CloudShareRelayErrorKind.RateLimited,
                "Knowz Cloud rate limit reached. Please try again shortly."),
            _ => new CloudShareRelayException(
                CloudShareRelayErrorKind.UpstreamUnavailable,
                "Knowz Cloud Share Relay returned an unexpected error.")
        };
    }

    private static async Task<RelayApiEnvelope<T>?> ReadEnvelopeAsync<T>(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var envelope = await JsonSerializer.DeserializeAsync<RelayApiEnvelope<T>>(stream, InboundJsonOptions, ct);
            if (envelope is not null && envelope.Success == false)
            {
                throw new CloudShareRelayException(
                    CloudShareRelayErrorKind.InvalidRequest,
                    "Knowz Cloud rejected the share relay request.");
            }
            return envelope;
        }
        catch (JsonException ex)
        {
            throw new CloudShareRelayException(
                CloudShareRelayErrorKind.UpstreamUnavailable,
                "Knowz Cloud Share Relay returned an unreadable response.",
                ex);
        }
    }

    private static async Task<string?> TryReadSafeErrorMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var envelope = await JsonSerializer.DeserializeAsync<RelayErrorWire>(stream, InboundJsonOptions, ct);
            var candidate = envelope?.Error ?? envelope?.Message;
            if (string.IsNullOrWhiteSpace(candidate))
                return null;

            var trimmed = candidate.Trim();
            if (trimmed.Length > 240)
                trimmed = trimmed[..240];

            // Never surface anything that resembles an API key or bearer token.
            if (trimmed.Contains("ukz_", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("ksh_", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return trimmed;
        }
        catch
        {
            return null;
        }
    }

    private static CloudRelayShareDto MapShare(CloudRelayShareWire wire)
    {
        Guid? sourceItemId = !string.IsNullOrWhiteSpace(wire.SourceItemId)
            && Guid.TryParse(wire.SourceItemId, out var parsed)
            && parsed != Guid.Empty
            ? parsed
            : null;

        return new CloudRelayShareDto(
            ShortCode: wire.ShortCode!.Trim(),
            ShareUrl: wire.ShareUrl!.Trim(),
            Title: CapString(wire.Title, 500) ?? string.Empty,
            AccessLevel: CapString(wire.AccessLevel, 64) ?? "Public",
            PageLayout: CapString(wire.PageLayout, 64) ?? "auto",
            PagePalette: CapString(wire.PagePalette, 64) ?? "auto",
            IsActive: wire.IsActive ?? true,
            CreatedAt: wire.CreatedAt ?? DateTime.UtcNow,
            PendingContributionCount: Math.Max(0, wire.PendingContributionCount ?? 0),
            SourceItemId: sourceItemId);
    }

    private static string? CapString(string? value, int maxLength)
    {
        if (value is null) return null;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private sealed class RelayApiEnvelope<T>
    {
        public bool? Success { get; set; }
        public T? Data { get; set; }
        public string? Message { get; set; }
        public string? Error { get; set; }
    }

    private sealed class RelayErrorWire
    {
        public string? Error { get; set; }
        public string? Message { get; set; }
    }

    private sealed class CloudRelayShareWire
    {
        public string? ShortCode { get; set; }
        public string? ShareUrl { get; set; }
        public string? Title { get; set; }
        public string? AccessLevel { get; set; }
        public string? PageLayout { get; set; }
        public string? PagePalette { get; set; }
        public bool? IsActive { get; set; }
        public DateTime? CreatedAt { get; set; }
        public int? PendingContributionCount { get; set; }
        public string? SourceItemId { get; set; }
    }

    private sealed class CloudRelayContributionWire
    {
        public string? Id { get; set; }
        public string? ShortCode { get; set; }
        public string? Kind { get; set; }
        public string? AuthorName { get; set; }
        public string? AuthorContact { get; set; }
        public string? Content { get; set; }
        public DateTime? CreatedAt { get; set; }
        public string? Status { get; set; }
        public string? FileName { get; set; }
        public string? ContentType { get; set; }
    }
}
