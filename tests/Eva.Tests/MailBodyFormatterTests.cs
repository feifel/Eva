using Eva.Backend.Services.Requests;

namespace Eva.Tests;

/// <summary>
/// The mail body formatter (full-body fetch, 2027-01-01, §6.10): text passthrough,
/// html → Markdown (ReverseMarkdown, CommonMark flavor — the REAL converter, no seam,
/// for the conversion fixtures), the Outlook quoted-history cleanup, the blank-line
/// collapse, the 64 KB cap with the shared truncation marker, and the failure
/// fallback. The <c>convertHtml</c> test seam isolates the cleanup/cap rules from
/// the converter (deterministic failure-path coverage — the converter does not
/// throw on ordinary strings). No Graph, no network, no models (§13).
/// </summary>
public sealed class MailBodyFormatterTests
{
    // -- text passthrough & the preview path -------------------------------------------------------------

    [Fact]
    public void TextContentType_RidesAsIs()
    {
        var result = MailBodyFormatter.Format("text", "Hello\nworld — as-is.", "preview");
        Assert.Equal("Hello\nworld — as-is.", result.Body);
        Assert.False(result.ConversionFailed);
    }

    [Fact]
    public void UnknownContentType_RidesAsText()
    {
        // Graph only defines text|html; anything else must not blow up — it rides
        // as text (the safest reading: no conversion, no loss).
        var result = MailBodyFormatter.Format("markdown-ish", "**keep**", "preview");
        Assert.Equal("**keep**", result.Body);
        Assert.False(result.ConversionFailed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n  ")]
    public void MissingOrEmptyBody_FallsBackToPreview_WithoutFailure(string? content)
    {
        var result = MailBodyFormatter.Format("text", content, "the preview");
        Assert.Equal("the preview", result.Body);
        Assert.False(result.ConversionFailed);
    }

    [Fact]
    public void MissingBodyAndNoPreview_BodyIsNull()
    {
        var result = MailBodyFormatter.Format("html", null, null);
        Assert.Null(result.Body);
        Assert.False(result.ConversionFailed);
    }

    // -- html → Markdown (the REAL converter) ----------------------------------------------------------------

    [Fact]
    public void Html_ConvertsHeadingsLinksLists_BoldToMarkdown()
    {
        var html = "" +
            "<html><body>" +
            "<h2>Quarterly review</h2>" +
            "<p>Please review the <a href=\"https://localhost/numbers\">Q1 numbers</a> — <strong>important</strong>.</p>" +
            "<ul><li>Revenue</li><li>Costs</li></ul>" +
            "</body></html>";

        var result = MailBodyFormatter.Format("html", html, "preview");

        Assert.False(result.ConversionFailed);
        var body = result.Body!;
        Assert.Contains("Quarterly review", body, StringComparison.Ordinal);
        Assert.Contains("[Q1 numbers](https://localhost/numbers)", body, StringComparison.Ordinal);
        Assert.Contains("**important**", body, StringComparison.Ordinal);
        Assert.Contains("Revenue", body, StringComparison.Ordinal);
        Assert.Contains("Costs", body, StringComparison.Ordinal);
        // Pure Markdown only — the request view renders with HTML disabled, so any
        // leaked tag would surface as literal markup.
        Assert.DoesNotContain("<", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Html_OutlookQuotedHistory_IsStripped_RealConverter()
    {
        // The end-to-end shape: real content above, an Outlook reply-quote below
        // (header block without the explicit marker — the shape the fake E2E seam
        // and real Outlook copies carry).
        var html = "" +
            "<div><p>Here is the updated plan.</p>" +
            "<div><div>From: Alice Manager<br>Sent: Friday, December 19, 2026 8:00 AM<br>" +
            "To: Bob Colleague<br>Subject: Q1 prep<br><br>The old thread continues here.</div></div></div>";

        var result = MailBodyFormatter.Format("html", html, "preview");

        var body = result.Body!;
        Assert.Contains("Here is the updated plan.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice Manager", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Subject: Q1 prep", body, StringComparison.Ordinal);
        Assert.DoesNotContain("The old thread continues here.", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Html_ScriptsStylesAndComments_NeverLeak()
    {
        var html = "" +
            "<div><p>Real content.</p>" +
            "<style>div { color: red }</style>" +
            "<script>var x = 1;</script>" +
            "<!--[if mso]>conditional comment<![endif]-->" +
            "<font color=\"#0000ff\">styled text</font></div>";

        var body = MailBodyFormatter.Format("html", html, "preview").Body!;

        Assert.Contains("Real content.", body, StringComparison.Ordinal);
        Assert.Contains("styled text", body, StringComparison.Ordinal); // <font> bypassed, text kept
        Assert.DoesNotContain("color: red", body, StringComparison.Ordinal);
        Assert.DoesNotContain("var x", body, StringComparison.Ordinal);
        Assert.DoesNotContain("mso", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<", body, StringComparison.Ordinal);
    }

    // -- cleanup rules (isolated via the identity converter seam) ----------------------------------------

    private static MailBodyFormat Clean(string markdown) =>
        MailBodyFormatter.Format("html", "<x/>", "preview", convertHtml: _ => markdown);

    [Fact]
    public void QuotedHistory_OriginalMessageMarker_IsStripped()
    {
        var result = Clean(
            "My new text.\n\n" +
            "-----Original Message-----\n" +
            "From: Alice Manager\nSent: Friday, December 19, 2026\nTo: Bob\nSubject: RE: Q1\n\n" +
            "The old thread continues here.");

        Assert.Equal("My new text.", result.Body);
        Assert.False(result.ConversionFailed);
    }

    [Fact]
    public void QuotedHistory_MarkerWithReplyPrefix_IsStripped()
    {
        var result = Clean("New.\nAW: -----Original Message-----\nFrom: A\nSubject: x\nold.");
        Assert.Equal("New.", result.Body);
    }

    [Fact]
    public void QuotedHistory_GermanOriginalMessageMarker_IsStripped()
    {
        // The German Outlook marker ("-----Ursprüngliche Nachricht-----", same
        // optional reply/forward prefix handling) — the Von:/Gesendet: header
        // block below it rides the marker cut (everything under the marker is
        // quoted history; the header-block path alone would also catch it).
        var result = Clean(
            "Neu.\n\n-----Ursprüngliche Nachricht-----\nVon: Alice Manager\nGesendet: Freitag, 19. Dezember 2026\nAn: Bob\nBetreff: Q1\n\nalter Text.");
        Assert.Equal("Neu.", result.Body);
    }

    [Fact]
    public void QuotedHistory_HeaderBlock_WithoutMarker_IsStripped()
    {
        var result = Clean(
            "New text.\n\nFrom: Alice Manager\nSent: Friday, December 19, 2026\nTo: Bob\nSubject: Q1\n\nold text.");
        Assert.Equal("New text.", result.Body);
    }

    [Fact]
    public void QuotedHistory_GermanHeaderBlock_IsStripped()
    {
        var result = Clean(
            "Neu.\n\nVon: Alice Manager\nGesendet: Freitag, 19. Dezember 2026\nAn: Bob\nBetreff: Q1\n\nalter Text.");
        Assert.Equal("Neu.", result.Body);
    }

    [Fact]
    public void QuotedHistory_LoneHeaderLine_IsNOTStripped()
    {
        // Conservative detection: a single label line without a partner within the
        // lookahead is prose, not a quoted-history block — it must survive.
        var text = "Thanks!\nFrom: alice@example.com is the sender of this mail.\n\n\nMore prose below.";
        var result = Clean(text);
        Assert.Equal(text.Trim(), result.Body);
    }

    [Fact]
    public void QuotedHistory_HeadersSeparatedByMoreThanTheLookahead_IsNOTStripped()
    {
        var lines = new List<string> { "Prose.", "From: somewhere" };
        lines.AddRange(Enumerable.Repeat("filler line that is not a header.", 12));
        lines.Add("To: someone far away");
        var result = Clean(string.Join('\n', lines));
        Assert.StartsWith("Prose.", result.Body, StringComparison.Ordinal);
        Assert.Contains("To: someone far away", result.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void BlankLineRuns_CollapseToASingleBlankLine()
    {
        // 5 consecutive newlines = 4 blank lines → collapse to ONE blank line (the
        // canonical Markdown paragraph break). Runs of at most 2 blank lines sit
        // BELOW the \n{4,} threshold and stay untouched.
        Assert.Equal("a\n\nb", Clean("a\n\n\n\n\nb").Body); // 4 blank lines → 1
        Assert.Equal("a\n\n\nb", Clean("a\n\n\nb").Body);     // 2 blank lines — untouched (below threshold)
        Assert.Equal("a\n\nb", Clean("a\n\nb").Body);         // 1 blank line — untouched
    }

    [Fact]
    public void Output_IsTrimmed()
    {
        Assert.Equal("content", Clean("\n\n  content  \n\n").Body);
    }

    // -- cap ------------------------------------------------------------------------------------------------

    [Fact]
    public void Cap_MarkerLandsInsideTheLimit_ExactlyOnce()
    {
        var huge = new string('x', RequestLimits.MaxBodyLength + 5000);
        var result = Clean(huge);

        Assert.Equal(RequestLimits.MaxBodyLength, result.Body!.Length);
        Assert.EndsWith(RequestLimits.BodyTruncationMarker, result.Body, StringComparison.Ordinal);
        // No double-marking: the marker appears exactly once (the service's own cap
        // sees a compliant body and passes it through unchanged).
        var marker = RequestLimits.BodyTruncationMarker;
        Assert.Equal(1, result.Body.Split(marker, StringSplitOptions.None).Length - 1);
        Assert.StartsWith(new string('x', RequestLimits.MaxBodyLength - marker.Length), result.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Cap_JustUnderTheLimit_PassesThrough()
    {
        var body = new string('y', RequestLimits.MaxBodyLength);
        Assert.Equal(body, Clean(body).Body);
    }

    // -- failure fallback ------------------------------------------------------------------------------------

    [Fact]
    public void ConverterException_FallsBackToPreview_AndFlagsFailure()
    {
        var result = MailBodyFormatter.Format(
            "html", "<p>whatever</p>", "the preview",
            convertHtml: _ => throw new InvalidOperationException("converter exploded"));

        Assert.Equal("the preview", result.Body);
        Assert.True(result.ConversionFailed);
    }

    [Fact]
    public void EmptyConversion_FallsBackToPreview_WithoutFailure()
    {
        // An image-only mail converts to nothing — the preview is strictly better
        // than an empty body, and it is NOT a converter "failure".
        var result = MailBodyFormatter.Format(
            "html", "<img src=\"logo.png\">", "the preview",
            convertHtml: _ => "   \n ");

        Assert.Equal("the preview", result.Body);
        Assert.False(result.ConversionFailed);
    }
}
