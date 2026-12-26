using Ganss.Xss;
using Markdig;
using Markdig.Extensions.EmphasisExtras;

namespace Eva.Web.Services;

/// <summary>
/// Markdown rendering for the Blazor UI (user decision 2026-12-26): the chat
/// assistant bubbles, the Wiki entry body view and the Requests request.md /
/// proposal.md views render sanitized HTML. Editing surfaces (textareas), the
/// user's own chat bubbles and the streaming bubble stay raw text, and the
/// Avalonia widget flyout is deliberately plain (user decision) — this service
/// is the SINGLE rendering contract for the Blazor surfaces.
///
/// Security model (two independent layers, §9):
///  1. Markdig renders with <c>DisableHtml()</c> — raw HTML inside model output
///     is escaped into visible text, never emitted as markup. (Markdig 1.x
///     removed the old <c>UseHtml()</c> opt-in; without DisableHtml the raw
///     HTML would pass through, so the call is load-bearing.)
///  2. The rendered fragment then goes through Ganss' <c>HtmlSanitizer</c>
///     (AngleSharp-based, MIT) with a strict ALLOWLIST (see <see cref="AllowedTags"/>):
///     only the tags Markdown itself needs survive; everything else
///     (script/style/iframe/img/…, every event-handler attribute, every
///     non-http(s)/mailto href) is dropped — along with its subtree, because
///     <c>KeepChildNodes</c> stays at the safe default of false. The
///     <c>PostProcessDom</c> pass re-enforces the (tag, attribute) PAIR list,
///     since the sanitizer's attribute allowlist is name-global.
///
/// Images are BLOCKED by default (decision, 2026-12-26): no Eva surface has a
/// use case for remote images yet, and §6.1 privacy rules out tracking pixels
/// from model output. If that ever changes, allow <c>img</c> with an
/// http/https-only <c>src</c> and no other attributes — nothing else.
///
/// Known cosmetic losses (accepted): table cell alignment (Markdig emits it as
/// a <c>style</c> attribute, which the allowlist strips) and the alt text of
/// blocked images.
/// </summary>
public static class MarkdownRenderer
{
    /// <summary>Tags the renderer may emit. Everything else — including every
    /// scripting/embedding element — is removed with its subtree.</summary>
    private static readonly string[] AllowedTags =
    [
        "h1", "h2", "h3", "h4", "h5", "h6",
        "p", "br", "hr",
        "strong", "em", "del",
        "code", "pre",
        "blockquote",
        "ul", "ol", "li",
        "a",
        "table", "thead", "tbody", "tr", "th", "td",
        // Task lists (Markdig) render a checkbox; it is inert (disabled) and
        // carries no URI — the only attribute-ful element allowed beyond `a`.
        "input",
    ];

    /// <summary>Allowed (tag, attribute) PAIRS. The PostProcessDom pass enforces
    /// them exactly — everything else is stripped, notably every <c>on*</c>
    /// handler, <c>style</c>, <c>class</c> and <c>src</c>.</summary>
    private static readonly (string Tag, string Attribute)[] AllowedAttributes =
    [
        ("a", "href"),
        ("input", "type"),
        ("input", "checked"),
        ("input", "disabled"),
    ];

    /// <summary>URI schemes that survive on <c>a href</c> — everything else
    /// (javascript:, data:, vbscript:, …) is dropped by the sanitizer.</summary>
    private static readonly string[] AllowedSchemes = ["http", "https", "mailto"];

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoLinks()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseTaskLists()
        .DisableHtml() // layer 1 — see the class summary
        .Build();

    /// <summary>Renders Markdown to sanitized HTML. Null/whitespace input yields
    /// the empty string (callers decide how to present that). The result is safe
    /// to emit as a <c>MarkupString</c>; no per-message caching (messages are
    /// short and rendered once per view change).
    ///
    /// Never throws: Markdig 1.8 raises <see cref="ArgumentException"/> ("depth
    /// limit exceeded") on nesting ≥ 64 levels — reachable from untrusted input
    /// (collector-filed request bodies, the wiki textarea, degenerate LLM output).
    /// Because the Blazor UI runs InteractiveServer with NO ErrorBoundary, an
    /// escaping render exception would tear down the circuit; the catch below
    /// degrades deterministically to the source as escaped plain text
    /// (<c>&lt;pre&gt;</c> + <c>HtmlEncode</c>) — content stays visible, no
    /// markdown semantics, no markup.</summary>
    public static string ToHtml(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return "";

        string html;
        try
        {
            html = Markdig.Markdown.ToHtml(markdown, Pipeline);
        }
        catch (ArgumentException)
        {
            // Nesting-depth bomb (Markdig's documented untrusted-input failure) —
            // see the method summary for the circuit-safety rationale.
            return "<pre>" + System.Net.WebUtility.HtmlEncode(markdown) + "</pre>";
        }

        return Sanitize(html);
    }

    /// <summary>Fresh sanitizer per call — configuration is a handful of hash
    /// sets and keeps the whole path free of shared mutable state (the pipeline
    /// above is the shared, immutable part; Markdig renders it concurrently-safe).</summary>
    private static string Sanitize(string html)
    {
        // Empty() starts from NOTHING — the default options pre-populate the
        // sanitizer's generous allowlist (img, div, form, …), which is exactly
        // what we must not inherit.
        var sanitizer = new HtmlSanitizer(HtmlSanitizerOptions.Empty());

        foreach (var tag in AllowedTags)
            sanitizer.AllowedTags.Add(tag);

        // The name-global attribute allowlist only gates by NAME; the pairs
        // (e.g. href belongs to `a` only) are enforced in PostProcessDom below.
        foreach (var (_, attribute) in AllowedAttributes.DistinctBy(pair => pair.Attribute))
            sanitizer.AllowedAttributes.Add(attribute);

        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in AllowedSchemes)
            sanitizer.AllowedSchemes.Add(scheme);

        // href must be recognised as a URI attribute for AllowedSchemes to
        // apply to it at all (Empty() clears this set too).
        sanitizer.UriAttributes.Add("href");

        sanitizer.PostProcessDom += (_, e) =>
        {
            foreach (var element in e.Document.QuerySelectorAll("*"))
            {
                foreach (var attribute in element.Attributes.ToArray())
                {
                    if (!AllowedAttributes.Contains((element.LocalName, attribute.Name)))
                        element.RemoveAttribute(attribute.Name);
                }
            }
        };

        return sanitizer.Sanitize(html);
    }
}