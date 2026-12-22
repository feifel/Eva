using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Tag frontmatter round-trip (review M5): the writer emits a quoted YAML flow
/// sequence, so the parser must split on commas OUTSIDE quotes — a tag containing a
/// comma survives as ONE tag (a naive Split(',') fragmented it and made the embedding
/// rebuild re-embed a different document).
/// </summary>
public sealed class WikiVocabularyTests
{
    [Fact]
    public void ParseTags_QuotedTagContainingComma_SurvivesAsOneTag()
    {
        var tags = new[] { "a,b", "normal" };
        var rendered = WikiVocabulary.ToFrontmatter(tags);
        Assert.Contains("\"a,b\"", rendered, StringComparison.Ordinal);

        var parsed = WikiVocabulary.ParseTags(rendered);
        Assert.Equal(["a,b", "normal"], parsed);
    }

    [Fact]
    public void ParseTags_RoundTrip_IsStable()
    {
        var tags = new[] { "sqlite", "fts5", "two words", "x,y,z" };
        var parsed = WikiVocabulary.ParseTags(WikiVocabulary.ToFrontmatter(tags));
        Assert.Equal(tags, parsed);
        // Re-rendering the parsed set is byte-identical (no re-embed churn).
        Assert.Equal(WikiVocabulary.ToFrontmatter(tags), WikiVocabulary.ToFrontmatter(parsed));
    }

    [Fact]
    public void ParseTags_UnquotedHandEditedList_KeepsCommaSplit()
    {
        Assert.Equal(["a", "b", "c"], WikiVocabulary.ParseTags("a, b, c"));
        Assert.Equal(["a", "b"], WikiVocabulary.ParseTags("[a, b]"));
    }

    [Fact]
    public void ParseTags_EscapedQuoteInsideTag_StaysIntact()
    {
        // Frontmatter.Quote escapes '"' as \" — the splitter must honour the escape so
        // the quoted region does not end early.
        var tags = new[] { "say \"hi\", ok" };
        var parsed = WikiVocabulary.ParseTags(WikiVocabulary.ToFrontmatter(tags));
        Assert.Equal(["say \"hi\", ok"], parsed);
    }

    [Fact]
    public void ParseTags_EmptyAndGarbage_ReturnEmpty()
    {
        Assert.Empty(WikiVocabulary.ParseTags(null));
        Assert.Empty(WikiVocabulary.ParseTags(""));
        Assert.Empty(WikiVocabulary.ParseTags("[]"));
    }
}