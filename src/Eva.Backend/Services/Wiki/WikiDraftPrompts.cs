using System.Text;
using Eva.Backend.Services.Vision;

namespace Eva.Backend.Services.Wiki;

/// <summary>
/// The wiki-draft prompt + strict JSON parser (§5.5 tab 4; Wave 2b: the draft turn's
/// explicit <c>DraftWiki</c> flag replaces the retired template 3): the LLM must answer
/// with <c>{"title": string, "tags": [string], "body": string Markdown}</c> — the same
/// defensive-parser discipline as the todo-proposal parser
/// (<see cref="Services.Actions.TodoProposalParser"/>) and the §6.1 vision parser:
/// code fences are stripped, EVERY schema deviation raises <see cref="WikiDraftException"/>
/// and the caller falls back to the deterministic draft — a wiki draft turn NEVER hangs
/// and NEVER ends without a proposal.
/// </summary>
public static class WikiDraftPrompts
{
    /// <summary>
    /// Machine-readable marker on the first prompt line. <see cref="Services.Llm.MockLlmProvider"/>
    /// dispatches on it to answer draft requests with a deterministic, parseable wiki
    /// draft (tests + demos run the whole draft pipeline without a model, §13) —
    /// ordinary chat turns never contain it, so chat behavior is untouched.
    /// </summary>
    public const string RequestMarker = "EVA-WIKI-DRAFT-REQUEST";

    /// <summary>
    /// Builds the draft request. <paramref name="draftContext"/> is the material the
    /// turn carries (attachment excerpts + wiki grounding — Wave 2b, replaces the
    /// retired template-3 rendered body); <paramref name="userText"/> is the raw turn
    /// text. An empty context is omitted entirely (the turn text alone is the request).
    /// </summary>
    public static string Build(string draftContext, string? userText)
    {
        var sb = new StringBuilder();
        sb.Append(RequestMarker).Append('\n');
        sb.Append("You are drafting a Markdown knowledge entry for a personal engineering wiki.\n");
        sb.Append("Answer with ONLY a JSON object (no commentary, no code fence):\n");
        sb.Append("{\"title\": \"<short title>\", \"tags\": [\"<tag>\", ...], \"body\": \"<markdown body>\"}\n");
        sb.Append("\n");
        sb.Append("Rules:\n");
        sb.Append($"- \"title\": short and descriptive (max {WikiLimits.MaxTitleLength} characters).\n");
        sb.Append($"- \"tags\": 0-{WikiLimits.MaxTags} short tags (max {WikiLimits.MaxTagLength} characters each).\n");
        sb.Append($"- \"body\": the complete Markdown knowledge entry (no frontmatter), max {WikiLimits.MaxBodyLength} characters.\n");
        sb.Append("- never include secrets, credentials or personal data beyond what the request contains.\n");
        sb.Append("\n");
        if (!string.IsNullOrWhiteSpace(draftContext))
        {
            sb.Append("Draft context:\n");
            sb.Append("<<<\n").Append(draftContext.Trim()).Append("\n>>>\n");
            sb.Append("\n");
        }
        sb.Append("User request: ").Append((userText ?? string.Empty).Trim()).Append('\n');
        return sb.ToString();
    }
}

/// <summary>Raised on ANY schema violation of a wiki-draft answer → deterministic fallback.</summary>
public sealed class WikiDraftException(string message) : Exception(message);

/// <summary>One parsed wiki draft (the inbox proposal's payload before review).</summary>
public sealed record WikiDraft(string Title, IReadOnlyList<string> Tags, string Body);

/// <summary>
/// Strict parser for the draft JSON — throws <see cref="WikiDraftException"/> on any
/// violation. Tag surplus is truncated (not an error); oversized/empty tags are
/// dropped; title/body are required and capped.
/// </summary>
public static class WikiDraftParser
{
    public static WikiDraft Parse(string content)
    {
        var text = VisionResponseParser.StripCodeFence(content);

        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new WikiDraftException($"draft model did not return a JSON object: {Snippet(ex.Message)}");
        }

        if (root is not System.Text.Json.Nodes.JsonObject obj)
            throw new WikiDraftException("draft model returned a shape other than {\"title\", \"tags\", \"body\"}");

        // -- title (required, non-empty, capped) ------------------------------------------
        if (obj["title"] is not System.Text.Json.Nodes.JsonValue titleNode ||
            !titleNode.TryGetValue<string>(out var titleRaw) ||
            string.IsNullOrWhiteSpace(titleRaw))
            throw new WikiDraftException("draft JSON is missing a non-empty 'title'");
        var title = titleRaw.Trim();
        if (title.Length > WikiLimits.MaxTitleLength)
            throw new WikiDraftException($"draft title exceeds the {WikiLimits.MaxTitleLength} character limit");

        // -- tags (optional array of strings; surplus truncated, oversized dropped) --------
        var tags = new List<string>();
        if (obj["tags"] is System.Text.Json.Nodes.JsonArray tagArray)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in tagArray.OfType<System.Text.Json.Nodes.JsonNode>())
            {
                if (node is not System.Text.Json.Nodes.JsonValue tagValue ||
                    !tagValue.TryGetValue<string>(out var tagRaw))
                    continue; // non-string tag — dropped, not fatal
                var tag = tagRaw.Trim();
                if (tag.Length == 0 || tag.Length > WikiLimits.MaxTagLength)
                    continue;
                if (seen.Add(tag))
                    tags.Add(tag);
                if (tags.Count >= WikiLimits.MaxTags)
                    break;
            }
        }
        else if (obj["tags"] is not null)
        {
            throw new WikiDraftException("draft 'tags' must be an array of strings");
        }

        // -- body (required Markdown, non-empty, capped) ------------------------------------
        if (obj["body"] is not System.Text.Json.Nodes.JsonValue bodyNode ||
            !bodyNode.TryGetValue<string>(out var bodyRaw) ||
            string.IsNullOrWhiteSpace(bodyRaw))
            throw new WikiDraftException("draft JSON is missing a non-empty 'body'");
        var body = bodyRaw.Trim();
        if (body.Length > WikiLimits.MaxBodyLength)
            throw new WikiDraftException($"draft body exceeds the {WikiLimits.MaxBodyLength} character limit");

        return new WikiDraft(title, tags, body);
    }

    private static string Snippet(string s) =>
        s.Length <= 160 ? s : string.Concat(s.AsSpan(0, 160), "…");
}

/// <summary>
/// The deterministic fallback draft (used on LLM timeout, provider fault or parse
/// failure): body = the raw response text (capped), title = the first non-empty line
/// trimmed (capped; empty raw → a generic title), tags = []. confidence stays null —
/// the documented marker distinguishing "clean LLM parse" (1.0) from "fallback".
/// </summary>
public static class WikiDraftFallback
{
    public static WikiDraft Build(string? rawText)
    {
        var raw = rawText ?? string.Empty;

        var title = "Wiki draft";
        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            title = trimmed.Length > WikiLimits.MaxTitleLength
                ? string.Concat(trimmed.AsSpan(0, WikiLimits.MaxTitleLength), "…")
                : trimmed;
            break;
        }

        var body = raw.Trim();
        if (body.Length > WikiLimits.MaxBodyLength)
            body = string.Concat(body.AsSpan(0, WikiLimits.MaxBodyLength), "…");
        if (body.Length == 0)
            body = "(the model returned an empty answer — the raw turn is in the conversation)";

        return new WikiDraft(title, [], body);
    }

    /// <summary>
    /// The readable chat preview for a wiki draft turn — the client receives ONE full
    /// assistant message with this (the raw JSON is never streamed to the user):
    /// <c># &lt;title&gt;</c> + body + a one-line note that the draft was saved as a
    /// WikiDraft REQUEST for review (Phase 10D-2a: the request pipeline replaced the
    /// legacy wiki inbox — the review surface is the Requests tab, 10D-2b).
    /// </summary>
    public static string BuildPreview(string title, string body) =>
        $"# {title}\n\n{body}\n\n---\nSaved as a **Wiki draft request** for review — approve, edit or discard it in the review queue.";
}
