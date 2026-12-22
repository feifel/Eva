using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// The §6.7 text-preparation rule: the deterministic document string (title + tags +
/// body, normalized, truncated) and its content hash — the idempotence key stored in
/// <c>wiki_entries.embedding_hash</c>.
/// </summary>
public sealed class EmbeddingDocumentTests
{
    [Fact]
    public void Build_Shape_IsTitleTagsBody_InFixedOrder()
    {
        var document = EmbeddingDocument.Build(
            "Vault architecture", ["storage", "git"], "The vault is the source of truth.", maxDocumentChars: 4000);

        Assert.Equal("Vault architecture\n\ntags: storage, git\n\nThe vault is the source of truth.", document);
    }

    [Fact]
    public void Build_WithoutTags_OmitsTheTagsLine()
    {
        var document = EmbeddingDocument.Build("Solo", [], "body text", 4000);
        Assert.Equal("Solo\n\nbody text", document);
    }

    [Fact]
    public void Build_WithoutBody_EndsAtTitle()
    {
        var document = EmbeddingDocument.Build("Only title", [], null, 4000);
        Assert.Equal("Only title", document);
    }

    [Fact]
    public void Build_IsDeterministic_AndNormalizesWhitespace()
    {
        var a = EmbeddingDocument.Build(
            "  CRLF\r\nTitle  ", ["x"], "line one  \r\n\r\n\r\nline two", 4000);
        var b = EmbeddingDocument.Build("CRLF\nTitle", ["x"], "line one\n\nline two", 4000);
        Assert.Equal(a, b);
        // CRLF/CR → LF, trailing whitespace trimmed, blank-line runs collapsed, title trimmed.
        Assert.DoesNotContain("\r", a);
        Assert.Contains("Title\n\ntags: x", a, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_TruncatesToTheDocumentedCharacterCap()
    {
        var longBody = new string('x', 10_000);
        var document = EmbeddingDocument.Build("T", [], longBody, maxDocumentChars: 500);
        Assert.Equal(500, document.Length);
        Assert.StartsWith("T\n\n", document, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_SameInput_SameHash_DifferentContent_DifferentHash()
    {
        var args = ("Same title", new[] { "a" }, "same body", 4000);
        var hash1 = EmbeddingDocument.Hash(EmbeddingDocument.Build(args.Item1, args.Item2, args.Item3, args.Item4));
        var hash2 = EmbeddingDocument.Hash(EmbeddingDocument.Build(args.Item1, args.Item2, args.Item3, args.Item4));
        var hash3 = EmbeddingDocument.Hash(EmbeddingDocument.Build("Other title", args.Item2, args.Item3, args.Item4));

        Assert.Equal(hash1, hash2); // stable across calls/processes (SHA-256)
        Assert.NotEqual(hash1, hash3);
        Assert.Matches("^[0-9a-f]{64}$", hash1);
    }

    [Fact]
    public void Build_RejectsNonPositiveCap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => EmbeddingDocument.Build("t", [], "b", maxDocumentChars: 0));
    }
}
