namespace Eva.Backend.Services.Vision;

/// <summary>
/// The prompts the vision pipeline sends to the local VLM (§6.3). The classification
/// prompt is the Phase-0 spike's measured v3 prompt (spike/REPORT.md: 20/20 schema
/// success, 18/20 activity match on 20 golden fixtures) — embedded verbatim so the
/// product does not depend on the spike directory at runtime.
/// </summary>
public static class VisionPrompts
{
    /// <summary>§6.1 worklog classification (JSON object answer, temperature 0).</summary>
    public const string ClassificationPrompt = """"
You are a worklog classifier for a desktop activity tracker. Look at the screenshot and decide what work is happening on this screen.

Return ONLY a JSON object with exactly these keys:
{
  "project": string or null,
  "task": string or null,
  "activity": "coding" | "meeting" | "writing" | "email" | "browsing" | "design" | "other",
  "confidence": number between 0.0 and 1.0,
  "summary": string
}

Activity guide:
- coding: source code in an editor/IDE, a terminal showing code or git output, or code hosting sites (GitHub etc.).
- writing: prose, notes, articles, or documents (.md/.txt/office) in an editor — no source code.
- browsing: a web browser showing news, articles, reference docs, wikis, search results, or Q&A sites.
- design: image editing or drawing tools (KolourPaint, GIMP, paint apps).
- meeting: a video/voice call UI.
- email: an email client.
- other: everything else — file managers, calculators, system monitors/log viewers, settings dialogs — or nothing work-related.

Important negatives:
- A calculator app is "other" — never coding.
- A file manager (Dolphin, Nautilus, Windows Explorer) is "other" — never browsing or coding.
- A notes or markdown file in an editor is "writing" — not coding, even with syntax highlighting or a dark theme.

Rules:
- Base the answer only on what is visible in the image.
- "project": software project or product visible (inferred from UI, code, file names, window titles); null if not inferable.
- "task": the current task or topic as a short phrase; null if not inferable.
- "activity": exactly one of the seven values above.
- "summary": one short sentence in English describing what is on screen.
- Never invent content that is not visible.
"""";

    /// <summary>The seven §6.1 activity values (order irrelevant; matching is case-insensitive).</summary>
    public static readonly IReadOnlyList<string> Activities =
        ["coding", "meeting", "writing", "email", "browsing", "design", "other"];

    /// <summary>Template 6 "Extract the text from the Screenshot" → Markdown (§5.3).</summary>
    public const string ExtractionPrompt = """"
Extract all text visible in this screenshot as Markdown.

Rules:
- Preserve the structure: headings, lists, tables and code blocks become Markdown headings, lists, tables and fenced code blocks.
- Transcribe text faithfully, including German text — do not translate.
- Output ONLY the Markdown extraction. No commentary, no explanations, no wrapping in a code fence.
- If there is no readable text, output exactly: (no text)
"""";

    /// <summary>
    /// Template 8 "Add this screenshot to my Todo List" (§5.3, Phase-3 chat-only form):
    /// the VLM extraction feeds a second pass over the chat LLM that proposes a todo
    /// entry (title + suggested next action). The Phase-5 TODO store is the hookup
    /// point — until then the proposal surfaces in the chat response only.
    /// </summary>
    public static string BuildScreenshotTodoPrompt(string extractedText, string? userNote)
    {
        var note = string.IsNullOrWhiteSpace(userNote)
            ? string.Empty
            : $"\n\nUser's additional request: {userNote.Trim()}";

        return
            "A screenshot was captured and its text extracted. Propose ONE todo entry for this screenshot.\n" +
            "\n" +
            "Extracted text (Markdown):\n" +
            "---\n" +
            extractedText +
            note +
            "\n" +
            "---\n" +
            "\n" +
            "Respond in Markdown with exactly these two lines:\n" +
            "**Todo:** <a short actionable title derived from the screenshot>\n" +
            "**Next action:** <one concrete suggested next step>\n" +
            "\n" +
            "Base the proposal only on the extracted text and the user's request. Never invent content.\n";
    }
}
