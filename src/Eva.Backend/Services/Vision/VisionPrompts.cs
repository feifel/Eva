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

    /// <summary>
    /// Screenshot text extraction → Markdown (§5.5/§6.3). Wave 2b (CR 2026-12-25):
    /// every chat turn carrying an image attachment runs the vision path when
    /// <c>vision:useLocalVisionOnly</c> — the extraction IS the chat answer (source=screenshot).
    /// (The former template-8 screenshot→todo pass is gone: screenshot→todo is now
    /// the <c>todo.create</c> action-handler path, §6.8.)
    /// </summary>
    public const string ExtractionPrompt = """"
Extract all text visible in this screenshot as Markdown.

Rules:
- Preserve the structure: headings, lists, tables and code blocks become Markdown headings, lists, tables and fenced code blocks.
- Transcribe text faithfully, including German text — do not translate.
- Output ONLY the Markdown extraction. No commentary, no explanations, no wrapping in a code fence.
- If there is no readable text, output exactly: (no text)
"""";
}
