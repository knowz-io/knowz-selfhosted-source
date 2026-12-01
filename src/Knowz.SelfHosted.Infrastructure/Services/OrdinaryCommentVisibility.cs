using System.Text.Json;

namespace Knowz.SelfHosted.Infrastructure.Services;

public static class OrdinaryCommentVisibility
{
    public static bool IsVisible(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return true;
        try
        {
            using var doc = JsonDocument.Parse(stored);
            var fields = doc.RootElement.EnumerateObject().Where(p => p.Name.Equals("moderationStatus", StringComparison.OrdinalIgnoreCase));
            // Existing self-hosted comments without a recorded status keep their historical visibility.
            return fields.All(f => f.Value.ValueKind == JsonValueKind.String && f.Value.GetString() == "Approved");
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
