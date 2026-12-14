using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Portability;

namespace Knowz.SelfHosted.Application.Services;

public static class ProtectedFileMetadata
{
    // Older standalone files can have an ordinary binary and a private filename without
    // a typed crypto graph. The extractor already substitutes "encrypted-file" for this field.
    public static bool ProtectsOnlyFileName(string json)
    {
        try
        {
            using var document = StrictJson.Parse(json, 1024 * 1024);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != 1 ||
                !root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
                return false;
            return fields.EnumerateObject().Count() == 1 && fields.TryGetProperty("fileName", out var name) &&
                name.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    public static string FileName(FileRecord file)
    {
        if (file.EncryptedFieldsJson == null) return file.FileName;
        using var document = StrictJson.Parse(file.EncryptedFieldsJson, 1024 * 1024);
        if (document.RootElement.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("fileName", out _)) return "encrypted-file";
        return file.FileName;
    }
}
