using System.Text.Json;
using System.Text.RegularExpressions;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Zero-migration helper for tracking lightweight Knowz Cloud share shortCodes inside
/// <c>Knowledge.PlatformData</c>, validating shortCodes against path injection, and
/// detecting encrypted envelopes or private key material before any outbound share push.
/// </summary>
public static partial class CloudShareMetadata
{
    public const string PlatformDataKey = "$knowz.selfhosted.cloudShares";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] PrivateKeyMarkers =
    [
        "AGE-SECRET-KEY-",
        "-----BEGIN PRIVATE KEY-----",
        "-----BEGIN RSA PRIVATE KEY-----",
        "-----BEGIN EC PRIVATE KEY-----",
        "-----BEGIN OPENSSH PRIVATE KEY-----",
        "-----BEGIN ENCRYPTED PRIVATE KEY-----",
        "-----BEGIN PGP PRIVATE KEY BLOCK-----"
    ];

    [GeneratedRegex("^[A-Za-z0-9_-]{3,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShortCodePattern();

    public static bool IsValidShortCode(string? shortCode) =>
        !string.IsNullOrWhiteSpace(shortCode) && ShortCodePattern().IsMatch(shortCode);

    /// <summary>
    /// Guard against transmitting encrypted envelopes or raw private key material to
    /// the Knowz Cloud Share Relay.
    /// </summary>
    public static bool ContainsEncryptedOrPrivateKeyMaterial(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();

        if (trimmed.StartsWith("knowz-encrypted-message-v2", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("\"typ\":\"knowz-encrypted-message-v2\"", StringComparison.OrdinalIgnoreCase)
            || (trimmed.StartsWith('{')
                && trimmed.Contains("\"alg\":\"A256GCM\"", StringComparison.OrdinalIgnoreCase)
                && trimmed.Contains("\"ciphertext\"", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (var marker in PrivateKeyMarkers)
        {
            if (trimmed.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static HashSet<string> ReadShortCodes(string? platformData)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(platformData))
            return result;

        try
        {
            using var doc = JsonDocument.Parse(platformData);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return result;

            if (!doc.RootElement.TryGetProperty(PlatformDataKey, out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    var code = element.GetString();
                    if (!string.IsNullOrWhiteSpace(code))
                        result.Add(code);
                }
            }
        }
        catch (JsonException)
        {
            // Tolerate non-JSON or malformed legacy PlatformData without crashing reads.
        }

        return result;
    }

    public static string? AddShortCode(string? platformData, string shortCode)
    {
        var values = ParseObject(platformData);
        var codes = ReadShortCodes(platformData);
        codes.Add(shortCode);
        values[PlatformDataKey] = JsonSerializer.SerializeToElement(codes.OrderBy(c => c, StringComparer.Ordinal).ToList(), Json);
        return JsonSerializer.Serialize(values, Json);
    }

    public static string? RemoveShortCode(string? platformData, string shortCode)
    {
        var values = ParseObject(platformData);
        var codes = ReadShortCodes(platformData);
        if (!codes.Remove(shortCode))
            return platformData;

        if (codes.Count == 0)
            values.Remove(PlatformDataKey);
        else
            values[PlatformDataKey] = JsonSerializer.SerializeToElement(codes.OrderBy(c => c, StringComparer.Ordinal).ToList(), Json);

        return values.Count == 0 ? null : JsonSerializer.Serialize(values, Json);
    }

    private static Dictionary<string, JsonElement> ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, Json)
                ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
    }
}
