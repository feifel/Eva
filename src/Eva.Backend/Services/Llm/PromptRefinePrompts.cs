using System.Text;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// The §5.2 ▾ "Refine the prompt text with AI" prompt (Wave 4-prep, CR 2026-12-25).
/// Follows the marker convention of the other bounded LLM legs
/// (<see cref="Wiki.WikiDraftPrompts"/>, <see cref="Actions.TodoProposalPrompts"/>):
/// <see cref="Services.Llm.MockLlmProvider"/> dispatches on <see cref="RequestMarker"/>
/// to answer refine requests deterministically (tests + demos exercise the whole leg
/// without a model, §13). Ordinary prompt texts never contain the marker, so chat
/// behavior is untouched.
/// </summary>
public static class PromptRefinePrompts
{
    /// <summary>Machine-readable marker on the first prompt line (mock dispatch).</summary>
    public const string RequestMarker = "EVA-REFINE-REQUEST";

    /// <summary>
    /// Builds the refine request: rewrite instructions + the prompt text delimited by
    /// <c>&lt;&lt;&lt;/&gt;&gt;&gt;</c> (the delimiter keeps the user's text unambiguous even
    /// when it contains instructions of its own). Attachments ride as provider content
    /// parts (never inside this text) — the rewrite may use them as context.
    /// </summary>
    public static string Build(string text)
    {
        var sb = new StringBuilder();
        sb.Append(RequestMarker).Append('\n');
        sb.Append("You are refining the prompt text a user types into a personal AI assistant's input field.\n");
        sb.Append("Rewrite the text between the delimiters: fix grammar and spelling, make it clearer and more concise, keep the original intent and language.\n");
        sb.Append("Reply with the refined text ONLY — no quotes, no explanations, no markdown fences.\n");
        sb.Append("\n");
        sb.Append("Prompt text:\n<<<\n").Append(text.Trim()).Append("\n>>>\n");
        return sb.ToString();
    }

    /// <summary>Extracts the text between the <c>&lt;&lt;&lt;/&gt;&gt;&gt;</c> delimiters (mock path).</summary>
    public static string? Extract(string prompt)
    {
        var start = prompt.IndexOf("<<<\n", StringComparison.Ordinal);
        var end = prompt.LastIndexOf("\n>>>", StringComparison.Ordinal);
        return start >= 0 && end > start ? prompt[(start + 4)..end] : null;
    }
}