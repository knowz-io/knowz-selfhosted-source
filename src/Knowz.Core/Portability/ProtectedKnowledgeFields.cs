using System.Text.Json;
namespace Knowz.Core.Portability;
/// <summary>Public companion projection only. The exact encrypted sidecar is never rewritten.</summary>
public static class ProtectedKnowledgeFields
{
    private static readonly IReadOnlyDictionary<string, string[]> ExtensionCompanionsByProtectedField =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["title"] = ["AiGeneratedTitle"],
            ["content"] = ["AttachmentContext", "AiTags"],
            ["summary"] = ["AiSummary", "AiSummaryStyle", "AiSummaryUserEdited", "LastSummaryInputHash", "SummaryRefinementGuidance"],
        };

    private static HashSet<string> ExpandProtectedExtensionKeys(JsonElement fields)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields.EnumerateObject())
        {
            names.Add(field.Name);
            if (ExtensionCompanionsByProtectedField.TryGetValue(field.Name, out var companions))
            {
                foreach (var companion in companions)
                    names.Add(companion);
            }
        }

        return names;
    }

    public static bool HasPlaintextExtensionCompanion(PortableKnowledge item)
    {
        if (string.IsNullOrWhiteSpace(item.EncryptedFieldsJson) || item.ExtensionData is null) return false;
        using var document = StrictJson.Parse(item.EncryptedFieldsJson, 8 * 1024 * 1024);
        var protectedNames = ExpandProtectedExtensionKeys(document.RootElement.GetProperty("fields"));
        return item.ExtensionData.Any(entry => protectedNames.Contains(entry.Key)
            && entry.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && (entry.Value.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(entry.Value.GetString())));
    }

    public static void RedactCompanions(PortableKnowledge item)
    {
        if (string.IsNullOrWhiteSpace(item.EncryptedFieldsJson)) return;
        using var document = StrictJson.Parse(item.EncryptedFieldsJson, 8 * 1024 * 1024);
        var root = document.RootElement;
        if (!root.TryGetProperty("schema", out var schema) || schema.GetString() != "knowz-encrypted-fields-v1"
            || !root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
            throw new KnowzArchiveException("Current protected fields use an unsupported profile.");
        if (fields.TryGetProperty("title", out _)) item.Title = "Encrypted item";
        if (fields.TryGetProperty("content", out _)) item.Content = "";
        if (fields.TryGetProperty("summary", out _)) item.Summary = null;
        if (fields.TryGetProperty("briefSummary", out _)) item.BriefSummary = null;
        var protectedNames = ExpandProtectedExtensionKeys(fields);
        foreach (var name in item.ExtensionData?.Keys.Where(protectedNames.Contains).ToList() ?? [])
            item.ExtensionData!.Remove(name);
    }
}
