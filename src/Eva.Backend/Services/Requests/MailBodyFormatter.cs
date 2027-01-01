using System.Text.RegularExpressions;
using ReverseMarkdown;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The result of formatting ONE collected mail body: the text that goes into the
/// request (capped, marker-consistent with the collector service's caps — a
/// pre-capped body is never marked twice, see
/// <see cref="RequestLimits.BodyTruncationMarker"/>) plus whether the HTML→Markdown
/// conversion FAILED (the graph collector counts those and logs ONE warning per
/// poll — never per item).
/// </summary>
/// <param name="Body">The body text to file — or <c>null</c> only when both the
/// full body and the <c>bodyPreview</c> fallback are absent/empty.</param>
/// <param name="ConversionFailed"><c>true</c> ONLY when the HTML converter threw —
/// <see cref="Body"/> then carries the item's <c>bodyPreview</c> fallback.</param>
public readonly record struct MailBodyFormat(string? Body, bool ConversionFailed);

/// <summary>
/// Formats a collected Graph mail body for the request pipeline (the full-body
/// fetch, 2027-01-01, §6.10). Pure and static — no Graph, no I/O, no clock: fully
/// unit-testable without any network or model.
///
/// <para><b>Rules (in order):</b></para>
/// <list type="number">
///   <item>missing/empty (or whitespace-only) <c>content</c> → the item's
///     <c>bodyPreview</c> — today's behavior, never a failure;</item>
///   <item><c>contentType</c> != <c>html</c> (i.e. <c>text</c>, and anything Graph
///     has not defined) → the content rides AS-IS;</item>
///   <item><c>html</c> → <b>ReverseMarkdown</b> (CommonMark flavor — the request
///     view renders Markdown with HTML disabled, so the output must be PURE
///     Markdown; Outlook wraps everything in <c>&lt;div&gt;</c>s, so block
///     pass-through and inline HTML tags are both off) + a cleanup pass:
///     Outlook quoted history stripped ("-----Original Message-----" marker —
///     the German client's "-----Ursprüngliche Nachricht-----" too — or a
///     conservative From:/Sent:/To:/Subject: header block; the German labels
///     Von:/Gesendet:/An:/Betreff: count as well), runs of 3+ blank lines
///     collapsed to ONE (the canonical Markdown paragraph break);</item>
///   <item>capped at <see cref="RequestLimits.MaxBodyLength"/> (64 KB) with the
///     collector's honest truncation marker INSIDE the limit — the same
///     <see cref="RequestLimits.BodyTruncationMarker"/> the collector service uses,
///     so its cap sees a compliant body and never marks twice.</item>
/// </list>
///
/// <para><b>Failure discipline:</b> any converter exception → the <c>bodyPreview</c>
/// fallback with <see cref="MailBodyFormat.ConversionFailed"/> set (the mail is
/// never lost over a conversion bug); a conversion that yields NOTHING (e.g. an
/// image-only mail) also falls back to the preview — but is not a "failure".
/// The COLLECTOR aggregates the failures and logs one warning per poll.</para>
/// </summary>
public static class MailBodyFormatter
{
    /// <summary>
    /// Formats one mail body. <paramref name="convertHtml"/> is a TEST seam that
    /// replaces the built-in ReverseMarkdown conversion (deterministic failure-path
    /// coverage — the converter does not throw on ordinary strings); production
    /// passes <c>null</c>.
    /// </summary>
    public static MailBodyFormat Format(
        string? contentType, string? content, string? bodyPreview,
        Func<string, string>? convertHtml = null)
    {
        // Missing/empty body → today's behavior: the bodyPreview path.
        if (string.IsNullOrWhiteSpace(content))
            return new MailBodyFormat(bodyPreview, ConversionFailed: false);

        // Text bodies (and anything Graph has not defined as html) ride as-is.
        if (!string.Equals(contentType?.Trim(), "html", StringComparison.OrdinalIgnoreCase))
            return new MailBodyFormat(content, ConversionFailed: false);

        string markdown;
        try
        {
            markdown = (convertHtml ?? ConvertOutlookHtml)(content);
        }
        catch (Exception)
        {
            // A converter failure never loses the mail: it keeps its bodyPreview.
            // The collector counts these and logs ONE warning per poll (not per item).
            return new MailBodyFormat(bodyPreview, ConversionFailed: true);
        }

        var cleaned = Cleanup(markdown);
        if (string.IsNullOrWhiteSpace(cleaned))
            return new MailBodyFormat(bodyPreview, ConversionFailed: false); // e.g. image-only mail

        return new MailBodyFormat(Cap(cleaned), ConversionFailed: false);
    }

    // -- conversion ---------------------------------------------------------------------------------------

    /// <summary>The production converter — see the class doc for the flavor rationale.</summary>
    private static string ConvertOutlookHtml(string html)
    {
        var config = new Config
        {
            // CommonMark flavor (lead-locked): round-trip-faithful, spec-compliant
            // Markdown — the request view renders with HTML disabled, so anything
            // that is not pure Markdown would surface as literal markup.
            Flavor = Config.MarkdownFlavor.CommonMark,
            // Outlook wraps the whole body in <div>s; CommonMark's round-trip
            // default would keep every <div> as RAW HTML (escaped into literal
            // text by the view). Convert blocks instead.
            CommonMarkPassThroughHtmlBlocks = false,
            // Inline formatting as Markdown (**bold**, [text](url)) instead of
            // inline HTML tags — same escaping argument as above.
            CommonMarkUseHtmlInlineTags = false,
        };
        // Outlook conditional comments ("<!--[if mso]>…") are parser noise.
        config.Formatting.RemoveComments = true;
        // Deterministic output on every OS (the default is Environment.NewLine;
        // the tests run on Windows AND Linux, the vault normalizes line endings).
        config.Formatting.OutputLineEnding = "\n";
        // Scripts/styles never belong in a body text.
        config.Preprocess
            .RemoveScripts()
            .RemoveStyles();
        // <font>/<o:p> & co are unknown wrappers in mail HTML — keep their text,
        // drop the tag (PassThrough would leak raw HTML into the body).
        config.Tags.Unknown = Config.UnknownTagsOption.Bypass;

        return new Converter(config).Convert(html);
    }

    // -- cleanup pass -------------------------------------------------------------------------------------

    /// <summary>Outlook's explicit quoted-reply marker — English
    /// ("-----Original Message-----") or German ("-----Ursprüngliche Nachricht-----"),
    /// optionally prefixed by a reply/forward tag like "AW:"/"RE:". Multiline — the
    /// marker sits on its own line; the quoted history follows it.</summary>
    private static readonly Regex OriginalMessageMarker = new(
        @"^[ \t]*(?:(?:re|aw|fw|wg|tr|vs)[ \t]*:[ \t]*)?-{3,}[ \t]*(?:original message|ursprüngliche nachricht)[ \t]*-{3,}[ \t]*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>One line of an Outlook quoted-reply header block — "From:/Sent:/To:/Subject:"
    /// (English client) or "Von:/Gesendet:/An:/Betreff:" (German client). The block is
    /// detected CONSERVATIVELY: a label line counts only when another label line
    /// follows within <see cref="HeaderBlockLookahead"/> lines — a lone "From:" in
    /// prose is not quoted history.</summary>
    private static readonly Regex MailHeaderLine = new(
        @"^[ \t]*(?:from|sent|to|subject|von|gesendet|an|betreff)[ \t]*:",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>How far ahead a label line must find another label line to count as a
    /// quoted-history block start (Outlook's headers sit directly on top of each
    /// other; blank lines between them are tolerated).</summary>
    private const int HeaderBlockLookahead = 10;

    /// <summary>Collapses runs of 3+ blank lines to a SINGLE blank line (the canonical
    /// Markdown paragraph break) — Outlook quotes accumulate empty paragraphs fast.
    /// (3 blank lines = 4 consecutive newlines; the conversion output is normalized
    /// to "\n" above. Runs of 1–2 blank lines stay untouched — below the threshold.)</summary>
    private static readonly Regex BlankLineRun = new(@"\n{4,}", RegexOptions.Compiled);

    private static string Cleanup(string markdown) =>
        BlankLineRun.Replace(StripQuotedHistory(markdown), "\n\n").Trim();

    /// <summary>Cuts the Outlook quoted history: the explicit marker wins wherever it
    /// appears; otherwise the first header BLOCK (label line + partner within the
    /// lookahead) — everything from the block's first line down is history.</summary>
    private static string StripQuotedHistory(string text)
    {
        var lines = text.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            if (OriginalMessageMarker.IsMatch(lines[i]))
                return string.Join('\n', lines, 0, i);
        }

        for (var i = 0; i < lines.Length; i++)
        {
            if (!MailHeaderLine.IsMatch(lines[i]))
                continue;
            var end = Math.Min(i + HeaderBlockLookahead, lines.Length - 1);
            for (var j = i + 1; j <= end; j++)
            {
                if (MailHeaderLine.IsMatch(lines[j]))
                    return string.Join('\n', lines, 0, i);
            }
        }

        return text;
    }

    // -- cap ------------------------------------------------------------------------------------------------

    /// <summary>Caps at <see cref="RequestLimits.MaxBodyLength"/> with the honest
    /// truncation marker INSIDE the limit — byte-for-byte the collector service's
    /// <c>TruncateBody</c> shape (shared marker constant → no double-marking).</summary>
    private static string Cap(string body) =>
        body.Length <= RequestLimits.MaxBodyLength
            ? body
            : string.Concat(
                body.AsSpan(0, RequestLimits.MaxBodyLength - RequestLimits.BodyTruncationMarker.Length),
                RequestLimits.BodyTruncationMarker);
}
