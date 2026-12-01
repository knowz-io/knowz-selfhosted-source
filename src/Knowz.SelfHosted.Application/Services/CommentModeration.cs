using System.Text.Json;

namespace Knowz.SelfHosted.Application.Services;

internal static class CommentModeration
{
    internal const string NativeApproval = """{"moderationStatus":"Approved"}""";
    private const string Field = "moderationStatus";

    internal static string? PreserveIfUnspecified(string? current, string? incoming)
    {
        if (string.IsNullOrEmpty(current)) return incoming;
        var replacement = Fields(incoming);
        if (replacement.ContainsKey(Field)) return incoming;
        var existing = Fields(current);
        if (!existing.TryGetValue(Field, out var status)) return incoming;
        replacement[Field] = status;
        return JsonSerializer.Serialize(replacement);
    }

    internal static bool ApplyStatusAtSameTimestamp(Knowz.Core.Entities.KnowledgeComment stored, Dictionary<string, JsonElement>? supplied)
    {
        if (supplied == null || !supplied.TryGetValue(Field, out var incoming)) return false;
        var existing = Fields(stored.PlatformData);
        if (existing.TryGetValue(Field, out var current) && JsonElement.DeepEquals(current, incoming)) return false;
        existing[Field] = incoming;
        stored.PlatformData = JsonSerializer.Serialize(existing);
        return true;
    }

    private static Dictionary<string, JsonElement> Fields(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new(StringComparer.OrdinalIgnoreCase) :
        new(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? [], StringComparer.OrdinalIgnoreCase);
}
