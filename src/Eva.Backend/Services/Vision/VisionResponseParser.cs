using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Vision;

/// <summary>
/// Parses the two VLM answer shapes into typed results:
/// <list type="bullet">
///   <item>classification — the §6.1 JSON schema (spike-verified: models sometimes wrap
///     the object in a ```json fence even when told not to, so fences are stripped
///     before parsing, exactly like the Phase-0 spike did);</item>
///   <item>extraction — Markdown text, passed through trimmed.</item>
/// </list>
/// Every deviation (non-JSON, missing/invalid schema keys) raises a
/// <see cref="VisionException"/> with a user-presentable message — the chat pipeline
/// surfaces it as an SSE `error` frame instead of persisting a half-baked answer.
/// </summary>
public static class VisionResponseParser
{
    private const int SnippetLimit = 500;

    /// <summary>Parses a §6.1 classification answer. Throws <see cref="VisionException"/> on any schema violation.</summary>
    public static VisionClassification ParseClassification(string content)
    {
        var text = StripCodeFence(content);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new VisionException(
                $"vision model did not return a JSON object ({Snippet(ex.Message)}): {Snippet(text)}", ex);
        }

        if (root is not JsonObject obj)
            throw new VisionException($"vision model returned a non-object JSON answer: {Snippet(text)}");

        // -- activity (required, one of the seven §6.1 values) ------------------------
        if (obj["activity"] is not JsonValue activityValue ||
            !activityValue.TryGetValue<string>(out var activityRaw) ||
            !VisionPrompts.Activities.Contains(activityRaw.Trim().ToLowerInvariant(), StringComparer.Ordinal))
        {
            throw new VisionException(
                $"vision model returned an invalid 'activity' (expected one of: " +
                $"{string.Join(", ", VisionPrompts.Activities)}): {Snippet(text)}");
        }

        // -- confidence (required, number in [0, 1]) -----------------------------------
        if (obj["confidence"] is not JsonValue confidenceValue ||
            !confidenceValue.TryGetValue<double>(out var confidence) ||
            confidence is < 0.0 or > 1.0)
        {
            throw new VisionException($"vision model returned an invalid 'confidence' (expected a number in [0, 1]): {Snippet(text)}");
        }

        // -- summary (required, string) ------------------------------------------------
        if (obj["summary"] is not JsonValue summaryValue ||
            !summaryValue.TryGetValue<string>(out var summary) ||
            string.IsNullOrWhiteSpace(summary))
        {
            throw new VisionException($"vision model returned an invalid 'summary' (expected a non-empty string): {Snippet(text)}");
        }

        // -- project / task (optional, string or null) ---------------------------------
        var project = ParseOptionalString(obj, "project", text);
        var task = ParseOptionalString(obj, "task", text);

        return new VisionClassification(
            Project: project,
            Task: task,
            Activity: activityRaw.Trim().ToLowerInvariant(),
            Confidence: confidence,
            Summary: summary.Trim());
    }

    /// <summary>Template 6 answer: Markdown text, trimmed. Empty extractions are an error.</summary>
    public static string ParseExtraction(string content)
    {
        var text = content.Trim();
        if (text.Length == 0)
            throw new VisionException("vision model returned an empty text extraction");
        return text;
    }

    private static string? ParseOptionalString(JsonObject obj, string key, string fullText)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
            return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var s))
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        throw new VisionException($"vision model returned a non-string '{key}': {Snippet(fullText)}");
    }

    /// <summary>Strips a wrapping ```…``` fence (with optional `json` language tag).</summary>
    public static string StripCodeFence(string content)
    {
        var text = content.Trim();
        if (!text.StartsWith("```", StringComparison.Ordinal))
            return text;

        var firstBreak = text.IndexOf('\n');
        if (firstBreak < 0)
            return text.Trim('`');

        var end = text.LastIndexOf("```", StringComparison.Ordinal);
        if (end <= firstBreak)
            return text.Trim('`');

        return text[(firstBreak + 1)..end].Trim();
    }

    private static string Snippet(string s)
    {
        s = s.Trim();
        return s.Length <= SnippetLimit ? s : string.Concat(s.AsSpan(0, SnippetLimit), "…");
    }
}
