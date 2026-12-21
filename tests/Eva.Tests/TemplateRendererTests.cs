using Eva.Backend.Services.Templates;

namespace Eva.Tests;

/// <summary>Template placeholder rendering (§5.3) — the shared backend implementation
/// every client uses (chat pipeline + /api/templates/{id}/render preview).</summary>
public sealed class TemplateRendererTests
{
    [Fact]
    public void ReplacesAllKnownPlaceholders()
    {
        var body = "Text: {text} | Screenshot: {screenshot} | Prompt: {prompt} | Worklog: {worklog} | Wiki: {wiki_context}";
        var rendered = TemplateRenderer.Render(body, new TemplateContext(
            Text: "hello", Screenshot: "[shot]", Prompt: "why?", Worklog: "worked on Eva", WikiContext: "wiki-x"));

        Assert.Equal("Text: hello | Screenshot: [shot] | Prompt: why? | Worklog: worked on Eva | Wiki: wiki-x", rendered);
    }

    [Fact]
    public void AbsentValues_RenderAsEmpty()
    {
        var rendered = TemplateRenderer.Render("A{text}B", null);
        Assert.Equal("AB", rendered);
    }

    [Fact]
    public void UnknownPlaceholders_AreLeftVerbatim()
    {
        // {xxx} and {error} appear in the §5.3 default templates — authoring aids, not slots.
        var rendered = TemplateRenderer.Render("Explain {xxx} — {error} happened. Text: {text}",
            new TemplateContext(Text: "t"));
        Assert.Equal("Explain {xxx} — {error} happened. Text: t", rendered);
    }

    [Fact]
    public void Placeholders_AreCaseInsensitive()
    {
        Assert.Equal("hi", TemplateRenderer.Render("{TEXT}", new TemplateContext(Text: "hi")));
        Assert.Equal("hi", TemplateRenderer.Render("{Prompt}", new TemplateContext(Prompt: "hi")));
    }

    [Fact]
    public void RepeatedPlaceholders_AreAllReplaced()
    {
        Assert.Equal("a-b-a", TemplateRenderer.Render("{prompt}-{text}-{prompt}",
            new TemplateContext(Prompt: "a", Text: "b")));
    }

    [Fact]
    public void KnownPlaceholders_ListMatchesSpec()
    {
        Assert.Equal(
            ["text", "screenshot", "prompt", "worklog", "wiki_context"],
            TemplateRenderer.KnownPlaceholders);
    }

    [Fact]
    public void Render_WithoutPlaceholders_IsIdentity()
    {
        const string body = "No placeholders here.";
        Assert.Equal(body, TemplateRenderer.Render(body, new TemplateContext(Text: "x")));
    }
}
