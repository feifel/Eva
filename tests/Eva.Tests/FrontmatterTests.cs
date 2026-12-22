using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>
/// Frontmatter quoting (<see cref="Frontmatter.Quote"/> / <see cref="Frontmatter.Unquote"/>):
/// arbitrary user text (titles, project names, attachment names) must survive the
/// vault round-trip exactly, and unquoted legacy values must keep parsing unchanged.
/// </summary>
public sealed class FrontmatterTests
{
    [Theory]
    [InlineData("plain")]
    [InlineData("with \"quotes\"")]
    [InlineData("with \\ backslash")]
    [InlineData("with: colon and #hash")]
    [InlineData("with\nnewline")]
    [InlineData("café ☕ — emoji")]
    [InlineData("")]
    public void Quote_Unquote_RoundTripsExactly(string value)
    {
        var quoted = Frontmatter.Quote(value);
        Assert.StartsWith("\"", quoted, StringComparison.Ordinal);
        Assert.EndsWith("\"", quoted, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", quoted[1..^1]); // stays on ONE physical line
        Assert.Equal(value, Frontmatter.Unquote(quoted));
    }

    [Fact]
    public void Parse_UnquotedValues_PassThroughUnchanged()
    {
        // Backward compatibility: plain `key: value` records (no quotes) parse as before.
        var (fields, body) = Frontmatter.Parse("""
            ---
            id: todo-1
            title: Buy milk
            created_at: 2026-12-20T09:00:00Z
            ---
            The body.
            """);

        Assert.Equal("todo-1", Frontmatter.Get(fields, "id"));
        Assert.Equal("Buy milk", Frontmatter.Get(fields, "title"));
        Assert.Equal("2026-12-20T09:00:00Z", Frontmatter.Get(fields, "created_at"));
        Assert.Equal("The body.", body);
    }

    [Fact]
    public void Parse_QuotedValues_AreUnescaped()
    {
        // Frontmatter line: title: "He said \"no\" — C:\\x"  →  Unquote resolves the
        // escape pairs Quote writes.
        var (fields, _) = Frontmatter.Parse("---\ntitle: \"He said \\\"no\\\" — C:\\\\x\"\n---\n");
        Assert.Equal("""He said "no" — C:\x""", Frontmatter.Get(fields, "title"));
    }
}