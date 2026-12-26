using Eva.Web.Services;

namespace Eva.Tests;

/// <summary>
/// Markdown rendering for the Blazor surfaces (user decision 2026-12-26 — chat
/// assistant bubbles, Wiki entry body, Requests request.md/proposal views):
/// the happy-path HTML fragments, and the security contract — raw HTML is
/// escaped (Markdig DisableHtml), the allowlist sanitizer drops everything
/// outside the tag/attribute/scheme whitelist (Ganss HtmlSanitizer on
/// AngleSharp). See Eva.Web.Services.MarkdownRenderer for the model.
/// </summary>
public sealed class MarkdownRendererTests
{
    // -- happy path: expected fragments -----------------------------------------------

    [Theory]
    [InlineData("# Head", "<h1>Head</h1>")]
    [InlineData("### Deep", "<h3>Deep</h3>")]
    [InlineData("**bold**", "<strong>bold</strong>")]
    [InlineData("*em*", "<em>em</em>")]
    [InlineData("`code`", "<code>code</code>")]
    [InlineData("~~gone~~", "<del>gone</del>")]
    [InlineData("> quote", "<blockquote>")]
    [InlineData("---", "<hr")]
    [InlineData("- one\n- two", "<ul>")]
    [InlineData("1. one", "<ol>")]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |", "<table>")]
    [InlineData("| a |\n|---|---|\n| 1 |", "<th>a</th>")]
    public void ToHtml_RendersExpectedFragments(string markdown, string expectedFragment)
    {
        Assert.Contains(expectedFragment, MarkdownRenderer.ToHtml(markdown), StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_FencedCodeBlock_RendersPreWithCode()
    {
        var html = MarkdownRenderer.ToHtml("```csharp\nvar x = 1;\n```");

        Assert.Contains("<pre><code>", html, StringComparison.Ordinal);
        Assert.Contains("var x = 1;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_TaskList_RendersInertCheckbox()
    {
        var html = MarkdownRenderer.ToHtml("- [ ] todo\n- [x] done");

        Assert.Contains("<input", html, StringComparison.Ordinal);
        Assert.Contains("type=\"checkbox\"", html, StringComparison.Ordinal);
        Assert.Contains("disabled", html, StringComparison.Ordinal);
        Assert.Contains("checked", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_AutoLinkAndMailto_SurviveWithScheme()
    {
        var html = MarkdownRenderer.ToHtml("see www.example.com and [mail](mailto:x@y.z) and [ok](https://a.dev/p)");

        Assert.Contains("href=\"http://www.example.com\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"mailto:x@y.z\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://a.dev/p\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_NestedList_RendersNestedUl()
    {
        var html = MarkdownRenderer.ToHtml("- a\n  - b\n    - c");

        // three levels → at least three <ul> opens (fragment contains them all)
        var opens = System.Text.RegularExpressions.Regex.Matches(html, "<ul>").Count;
        Assert.True(opens >= 3, $"expected >= 3 nested <ul>, got {opens}: {html}");
    }

    [Fact]
    public void ToHtml_StrikethroughOnly_NoSubSupSideEffects()
    {
        // EmphasisExtraOptions.Strikethrough — the ~~ feature only; ~sub~ stays text.
        var html = MarkdownRenderer.ToHtml("~~strike~~ ~sub~");

        Assert.Contains("<del>strike</del>", html, StringComparison.Ordinal);
        Assert.Contains("~sub~", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<sub>", html, StringComparison.Ordinal);
    }

    // -- security: raw HTML is escaped, never passed through (layer 1) ------------------

    [Fact]
    public void ToHtml_RawScriptBlock_IsEscapedText_NeverAScriptTag()
    {
        var html = MarkdownRenderer.ToHtml("before\n\n<script>alert(1)</script>\n\nafter");

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("before", html, StringComparison.Ordinal); // surrounding text survives
        Assert.Contains("after", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_RawHtmlTag_IsEscapedText()
    {
        var html = MarkdownRenderer.ToHtml("<b>raw</b> <iframe src=//evil></iframe>");

        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<iframe", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;b&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_InlineHtmlInParagraph_IsEscaped()
    {
        var html = MarkdownRenderer.ToHtml("text with <span onclick=\"alert(1)\">inline</span> here");

        // No live element — the markup survives only as escaped, visible text
        // (the words onclick/src inside it are inert text, not attributes).
        Assert.DoesNotContain("<span", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;span", html, StringComparison.Ordinal);
        Assert.Contains("alert(1)", html, StringComparison.Ordinal); // as text
    }

    // -- security: allowlist sanitizer (layer 2, defense in depth) ----------------------

    [Theory]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](JaVaScRiPt:alert(1))")]
    [InlineData("[x](data:text/html,<script>alert(1)</script>)")]
    [InlineData("[x](vbscript:msgbox(1))")]
    [InlineData("[x](   javascript:alert(1))")]
    public void ToHtml_DangerousLinkScheme_HrefIsDropped(string markdown)
    {
        var html = MarkdownRenderer.ToHtml(markdown);

        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vbscript:", html, StringComparison.OrdinalIgnoreCase);
        // the link text survives as an anchor without href — not a dead end for the reader
        Assert.Contains("<a", html, StringComparison.Ordinal);
        Assert.Contains(">x</a>", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("x <vbscript:msgbox(1)> y")]
    public void ToHtml_AutolinkedDangerousScheme_LiveHrefIsStripped(string markdown)
    {
        // Markdig's autolink parser turns ANY <scheme:...> into a live anchor —
        // even with DisableHtml() active — so this is the ONE route where the
        // renderer itself emits a dangerous href before layer 2 sees it. The
        // allowlist must strip it; pinned so a refactor of either layer can't
        // silently regress this.
        var html = MarkdownRenderer.ToHtml(markdown);

        Assert.DoesNotContain("href=\"javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"vbscript:", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("[x](javascript&#58;alert(1))")]
    [InlineData("[x](&#106;avascript:alert(1))")]
    public void ToHtml_EntityEncodedScheme_HrefIsDropped(string markdown)
    {
        // Entity-encoded colons / letters in a link destination must not sneak
        // a dangerous scheme past the scheme check (the sanitizer screens both
        // the decoded value and entity-encoded forms).
        var html = MarkdownRenderer.ToHtml(markdown);

        Assert.DoesNotContain("href=\"javascript", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"&#106;", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("&#58;alert", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_LinkTitle_IsNotEmitted()
    {
        // The allowlist carries no title attribute — Markdig's title= must not
        // survive into the output.
        var html = MarkdownRenderer.ToHtml("[x](https://ok.dev \"t\")");

        Assert.Contains("href=\"https://ok.dev\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("title=", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToHtml_AttributeBreakingUrl_IsPercentEncoded_NoLiveAttribute()
    {
        // Quotes/angle brackets in a link destination must never break out of
        // the href attribute: Markdig percent-encodes them, and the trailing
        // raw HTML stays escaped text — no live <img>, no live handler.
        var html = MarkdownRenderer.ToHtml("[x](https://ok.dev/\"> <img src=x onerror=alert(1)>)");

        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror=\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"https://ok.dev/%22%3E", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_RawAnchorWithScriptHref_IsEscapedByLayer1()
    {
        var html = MarkdownRenderer.ToHtml("<a href=\"javascript:alert(1)\">click</a>");

        // No LIVE anchor exists — the whole construct is escaped into text, so
        // the "javascript:" string is visible literal text, never a navigable href.
        Assert.DoesNotContain("<a ", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;a href=\"javascript:alert(1)\"&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_ImageWithOnError_IsEscapedText_NoLiveImgNoLiveHandler()
    {
        // Layer 1 escapes the raw HTML into text (the words onerror/src survive
        // as VISIBLE text only); layer 2 would drop the element anyway — and
        // images are blocked by decision (2026-12-26) regardless of source.
        var html = MarkdownRenderer.ToHtml("<img src=x onerror=alert(1)>");

        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_MarkdownImage_IsBlocked()
    {
        // ![alt](url) is Markdig-emitted <img> markup (not raw HTML) — the
        // allowlist still blocks it (no tracking pixels from model output).
        var html = MarkdownRenderer.ToHtml("![alt](https://example.com/x.png)");

        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.com", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_RichDocument_NoStrayAttributesSurvive()
    {
        // End-to-end allowlist check: the rendered fragment may only carry the
        // (tag, attribute) pairs the sanitizer allows — no style/class/src/…
        // slips through from Markdig's own output (e.g. pipe-table alignment
        // emits style="text-align: …", which must be stripped).
        var html = MarkdownRenderer.ToHtml("| a | b |\n|:--|--:|\n| 1 | 2 |\n\n- [x] task\n\n`c`\n\n[t](https://ok.dev)");

        Assert.DoesNotContain("style=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("class=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"https://ok.dev\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_OutputIsFragment_NeverDocumentScaffolding()
    {
        var html = MarkdownRenderer.ToHtml("# H\n\ntext");

        Assert.DoesNotContain("<html", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<head", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<body", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<!doctype", html, StringComparison.OrdinalIgnoreCase);
    }

    // -- edge cases ---------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\n")]
    public void ToHtml_NullOrWhitespace_YieldsEmptyString(string? markdown)
    {
        Assert.Equal("", MarkdownRenderer.ToHtml(markdown));
    }

    [Fact]
    public void ToHtml_NestingDepthBomb_FallsBackToEscapedSource_NoThrow()
    {
        // M1: Markdig 1.8 throws ArgumentException ("depth limit exceeded") at
        // nesting ≥ 64 — reachable from untrusted input (collector-filed bodies,
        // the wiki textarea, degenerate LLM output). The renderer must never
        // throw into the InteractiveServer circuit (no ErrorBoundary): the
        // fallback keeps the source visible as escaped plain text, without
        // markdown semantics.
        var bomb = string.Concat(Enumerable.Range(0, 64).Select(i => new string(' ', i * 2) + "- x\n"));

        var html = MarkdownRenderer.ToHtml(bomb);

        Assert.StartsWith("<pre>", html, StringComparison.Ordinal);
        Assert.EndsWith("</pre>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<ul>", html, StringComparison.Ordinal); // no markdown semantics
        Assert.Contains("- x", html, StringComparison.Ordinal); // source still visible
    }

    [Fact]
    public void ToHtml_NestingJustUnderTheLimit_RendersNormally()
    {
        // The boundary the fallback guards: depth 63 renders, depth 64 falls
        // back (see the bomb test). Depth-3 nesting is covered by
        // ToHtml_NestedList_RendersNestedUl.
        var deep = string.Concat(Enumerable.Range(0, 63).Select(i => new string(' ', i * 2) + "- x\n"));

        var html = MarkdownRenderer.ToHtml(deep);

        Assert.DoesNotContain("<pre>", html, StringComparison.Ordinal);
        Assert.Contains("<ul>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_LongDocument_RendersFully()
    {
        var md = string.Join("\n\n", Enumerable.Range(1, 50).Select(i => $"## Section {i}\n\nItem {i} with `code` and a [link](https://e.dev/{i})."));

        var html = MarkdownRenderer.ToHtml(md);

        Assert.Contains("<h2>Section 50</h2>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://e.dev/25\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ToHtml_RepeatedCalls_AreDeterministic()
    {
        const string md = "# T\n\n- [x] a\n- [ ] b\n\n| x |\n|---|\n| 1 |\n\n<script>bad()</script>\n\n[j](javascript:bad())";

        Assert.Equal(MarkdownRenderer.ToHtml(md), MarkdownRenderer.ToHtml(md));
    }
}