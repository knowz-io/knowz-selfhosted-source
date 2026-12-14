using System.Text.Json;
using System.Text.RegularExpressions;

namespace Knowz.SelfHosted.Infrastructure.Services;

internal enum SelfHostedPatchApplyStatus
{
    Applied,
    NoOp,
    NeedsFullRewrite,
    FallbackRequired
}

internal readonly record struct SelfHostedPatchApplyResult(
    SelfHostedPatchApplyStatus Status,
    string? UpdatedContent,
    int AppliedEditCount,
    string? Reason)
{
    public static SelfHostedPatchApplyResult Applied(string updatedContent, int editCount) =>
        new(SelfHostedPatchApplyStatus.Applied, updatedContent, editCount, null);

    public static SelfHostedPatchApplyResult NoOp(string originalContent) =>
        new(SelfHostedPatchApplyStatus.NoOp, originalContent, 0, null);

    public static SelfHostedPatchApplyResult NeedsFullRewrite() =>
        new(SelfHostedPatchApplyStatus.NeedsFullRewrite, null, 0, "Model requested full_rewrite");

    public static SelfHostedPatchApplyResult FallbackRequired(string reason) =>
        new(SelfHostedPatchApplyStatus.FallbackRequired, null, 0, reason);
}

/// <summary>
/// Standalone self-hosted helper for safe knowledge content amendment:
/// model-scaled output token budgets (lifting the old 4,000-token cap), <c>&lt;think&gt;</c> stripping
/// preserving Markdown code fences, and deterministic Targeted Patch Mode for large documents (&gt;= 6,000 chars).
/// </summary>
internal static class SelfHostedContentAmendmentHelper
{
    public const int PatchModeThresholdChars = 6_000;
    public const int DefaultMaxOutputTokens = 16_384;
    public const int MinPatchOutputTokens = 4_096;
    public const int MaxEditsPerPatch = 100;

    private static readonly Regex ThinkBlockRegex = new(
        @"<think\b[^>]*>.*?</think>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex UnclosedThinkOpenRegex = new(
        @"<think\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex JsonFenceRegex = new(
        @"^\s*```(?:json)?\s*\r?\n?(.*?)\r?\n?```\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public static int ComputeRewriteMaxOutputTokens(int originalChars, int instructionChars, int? deploymentMaxOutputTokens = null)
    {
        var effectiveMax = deploymentMaxOutputTokens is > 0
            ? Math.Min(deploymentMaxOutputTokens.Value, DefaultMaxOutputTokens)
            : DefaultMaxOutputTokens;
        long estimated = ((long)Math.Max(0, originalChars) + Math.Max(0, instructionChars)) / 3 + 2_048;
        var floor = Math.Min(DefaultMaxOutputTokens, effectiveMax);
        return (int)Math.Clamp(estimated, floor, effectiveMax);
    }

    public static int ComputePatchMaxOutputTokens(int instructionChars)
    {
        long estimated = (Math.Max(0, instructionChars) / 2) + 4_096;
        return (int)Math.Clamp(estimated, MinPatchOutputTokens, DefaultMaxOutputTokens);
    }

    public static string StripThinkingBlocksOnly(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string cleaned;
        try
        {
            cleaned = ThinkBlockRegex.Replace(raw, string.Empty);

            var strayClose = cleaned.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (strayClose >= 0)
            {
                cleaned = cleaned[(strayClose + "</think>".Length)..];
            }

            var unclosedMatch = UnclosedThinkOpenRegex.Match(cleaned);
            if (unclosedMatch.Success)
            {
                cleaned = cleaned[..unclosedMatch.Index];
            }
        }
        catch (RegexMatchTimeoutException)
        {
            cleaned = raw;
        }

        return cleaned.Trim();
    }

    public static string BuildPatchSystemPrompt() =>
        """
        You are a precise document editor. Apply the user's instruction to modify the document WITHOUT regenerating untouched sections.
        Respond with ONE valid JSON object and nothing else (no commentary, no markdown fences).

        Preferred schema for targeted edits:
        {
          "mode": "patch",
          "edits": [
            { "op": "replace", "oldText": "<exact unique verbatim substring from document>", "newText": "<replacement text>" },
            { "op": "insert_after", "anchor": "<exact unique verbatim substring>", "text": "<text to insert immediately after anchor>" },
            { "op": "insert_before", "anchor": "<exact unique verbatim substring>", "text": "<text to insert immediately before anchor>" },
            { "op": "append", "text": "<text to append to end of document>" },
            { "op": "prepend", "text": "<text to prepend to start of document>" },
            { "op": "delete", "oldText": "<exact unique verbatim substring to remove>" }
          ]
        }

        Rules:
        - Every "oldText" or "anchor" MUST appear verbatim and uniquely (exactly once) in the document.
        - Preserve untouched sections and trailing sections (such as [TAGS]) unless explicitly requested.
        - ONLY if the instruction requires rewriting most or all of the document, return: { "mode": "full_rewrite", "edits": [] }
        - ONLY if no edit is needed, return: { "mode": "patch", "noChange": true, "edits": [] }
        """;

    public static string BuildRewriteSystemPrompt() =>
        "You are a precise document editor. Apply the user's instruction to modify the document while preserving the complete original structure, untouched sections, and any trailing sections or tags. Return ONLY the complete updated document content — no explanations, never truncate.";

    public static string BuildUserPrompt(string existingContent, string instruction) =>
        $"Document:\n\n{existingContent}\n\n---\n\nInstruction: {instruction}";

    public static bool TryParseAndApplyPatch(
        string originalContent,
        string? rawModelResponse,
        out SelfHostedPatchApplyResult result)
    {
        originalContent ??= string.Empty;
        if (string.IsNullOrWhiteSpace(rawModelResponse))
        {
            result = SelfHostedPatchApplyResult.FallbackRequired("Patch response was empty.");
            return false;
        }

        var cleaned = StripThinkingBlocksOnly(rawModelResponse);
        try
        {
            var fenceMatch = JsonFenceRegex.Match(cleaned);
            if (fenceMatch.Success)
            {
                cleaned = fenceMatch.Groups[1].Value.Trim();
            }
        }
        catch (RegexMatchTimeoutException)
        {
            result = SelfHostedPatchApplyResult.FallbackRequired("Patch fence extraction timed out.");
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(cleaned);
        }
        catch (JsonException ex)
        {
            result = SelfHostedPatchApplyResult.FallbackRequired($"Malformed patch JSON: {ex.Message}");
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                result = SelfHostedPatchApplyResult.FallbackRequired("Patch JSON root is not an object.");
                return false;
            }

            var root = doc.RootElement;
            var mode = ReadOptionalString(root, "mode")?.Trim().ToLowerInvariant();
            if (mode is "full_rewrite" or "full-rewrite" or "rewrite")
            {
                result = SelfHostedPatchApplyResult.NeedsFullRewrite();
                return false;
            }

            if (mode is not null and not "patch")
            {
                result = SelfHostedPatchApplyResult.FallbackRequired($"Unsupported patch mode '{mode}'.");
                return false;
            }

            var noChange = (root.TryGetProperty("noChange", out var nc) && nc.ValueKind == JsonValueKind.True)
                || (root.TryGetProperty("no_change", out var ncs) && ncs.ValueKind == JsonValueKind.True);

            if (!root.TryGetProperty("edits", out var editsElement) || editsElement.ValueKind != JsonValueKind.Array)
            {
                result = noChange
                    ? SelfHostedPatchApplyResult.NoOp(originalContent)
                    : SelfHostedPatchApplyResult.FallbackRequired("Patch JSON missing 'edits' array.");
                return false;
            }

            var editCount = editsElement.GetArrayLength();
            if (editCount == 0)
            {
                result = noChange
                    ? SelfHostedPatchApplyResult.NoOp(originalContent)
                    : SelfHostedPatchApplyResult.FallbackRequired("Patch JSON contained 0 edits.");
                return false;
            }

            if (editCount > MaxEditsPerPatch)
            {
                result = SelfHostedPatchApplyResult.FallbackRequired($"Patch exceeded max edit count ({editCount}).");
                return false;
            }

            var usesCrlf = originalContent.Contains("\r\n", StringComparison.Ordinal);
            var working = usesCrlf ? originalContent.Replace("\r\n", "\n", StringComparison.Ordinal) : originalContent;

            var applied = 0;
            foreach (var edit in editsElement.EnumerateArray())
            {
                if (edit.ValueKind != JsonValueKind.Object)
                {
                    result = SelfHostedPatchApplyResult.FallbackRequired("Edit item is not an object.");
                    return false;
                }

                var op = ReadOptionalString(edit, "op")?.Trim().ToLowerInvariant();
                switch (op)
                {
                    case "replace":
                    {
                        var oldText = NormalizeLf(ReadOptionalString(edit, "oldText", "old_text", "anchor"));
                        var newText = NormalizeLf(ReadOptionalString(edit, "newText", "new_text", "text"));
                        if (string.IsNullOrEmpty(oldText) || newText is null || !TryFindUniqueMatch(working, oldText, out var idx))
                        {
                            result = SelfHostedPatchApplyResult.FallbackRequired("replace target missing or ambiguous.");
                            return false;
                        }
                        working = string.Concat(working.AsSpan(0, idx), newText, working.AsSpan(idx + oldText.Length));
                        applied++;
                        break;
                    }
                    case "delete":
                    {
                        var oldText = NormalizeLf(ReadOptionalString(edit, "oldText", "old_text", "anchor"));
                        if (string.IsNullOrEmpty(oldText) || !TryFindUniqueMatch(working, oldText, out var idx))
                        {
                            result = SelfHostedPatchApplyResult.FallbackRequired("delete target missing or ambiguous.");
                            return false;
                        }
                        working = string.Concat(working.AsSpan(0, idx), working.AsSpan(idx + oldText.Length));
                        applied++;
                        break;
                    }
                    case "insert_after":
                    {
                        var anchor = NormalizeLf(ReadOptionalString(edit, "anchor", "oldText", "old_text"));
                        var text = NormalizeLf(ReadOptionalString(edit, "text", "newText", "new_text"));
                        if (string.IsNullOrEmpty(anchor) || text is null || !TryFindUniqueMatch(working, anchor, out var idx))
                        {
                            result = SelfHostedPatchApplyResult.FallbackRequired("insert_after anchor missing or ambiguous.");
                            return false;
                        }
                        var pos = idx + anchor.Length;
                        working = string.Concat(working.AsSpan(0, pos), text, working.AsSpan(pos));
                        applied++;
                        break;
                    }
                    case "insert_before":
                    {
                        var anchor = NormalizeLf(ReadOptionalString(edit, "anchor", "oldText", "old_text"));
                        var text = NormalizeLf(ReadOptionalString(edit, "text", "newText", "new_text"));
                        if (string.IsNullOrEmpty(anchor) || text is null || !TryFindUniqueMatch(working, anchor, out var idx))
                        {
                            result = SelfHostedPatchApplyResult.FallbackRequired("insert_before anchor missing or ambiguous.");
                            return false;
                        }
                        working = string.Concat(working.AsSpan(0, idx), text, working.AsSpan(idx));
                        applied++;
                        break;
                    }
                    case "append":
                    {
                        var text = NormalizeLf(ReadOptionalString(edit, "text", "newText", "new_text"));
                        if (string.IsNullOrEmpty(text))
                        {
                            result = SelfHostedPatchApplyResult.FallbackRequired("append missing text.");
                            return false;
                        }
                        working = working.Length > 0 && !working.EndsWith('\n') && !text.StartsWith('\n')
                            ? string.Concat(working, "\n", text)
                            : string.Concat(working, text);
                        applied++;
                        break;
                    }
                    case "prepend":
                    {
                        var text = NormalizeLf(ReadOptionalString(edit, "text", "newText", "new_text"));
                        if (string.IsNullOrEmpty(text))
                        {
                            result = SelfHostedPatchApplyResult.FallbackRequired("prepend missing text.");
                            return false;
                        }
                        working = working.Length > 0 && !text.EndsWith('\n') && !working.StartsWith('\n')
                            ? string.Concat(text, "\n", working)
                            : string.Concat(text, working);
                        applied++;
                        break;
                    }
                    default:
                        result = SelfHostedPatchApplyResult.FallbackRequired($"Unsupported edit op '{op}'.");
                        return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(originalContent) && string.IsNullOrWhiteSpace(working))
            {
                result = SelfHostedPatchApplyResult.FallbackRequired("Patch would produce empty document content.");
                return false;
            }

            var finalContent = usesCrlf ? working.Replace("\n", "\r\n", StringComparison.Ordinal) : working;
            result = SelfHostedPatchApplyResult.Applied(finalContent, applied);
            return true;
        }
    }

    private static string? NormalizeLf(string? value) => value?.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string? ReadOptionalString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return null;
    }

    private static bool TryFindUniqueMatch(string content, string needle, out int index)
    {
        index = content.IndexOf(needle, StringComparison.Ordinal);
        if (index < 0) return false;
        if (content.IndexOf(needle, index + 1, StringComparison.Ordinal) >= 0)
        {
            index = -1;
            return false;
        }
        return true;
    }
}
