using Eva.Backend.Api;

namespace Eva.Tests;

/// <summary>
/// Direct unit tests for <see cref="ApiEndpoints.SanitizeFtsQuery"/> with adversarial
/// input: FTS5 syntax characters must be stripped to bare word tokens (FTS5 default
/// AND semantics); anything without word characters yields null (empty result set,
/// never a MATCH syntax error).
/// </summary>
public sealed class SanitizeFtsQueryTests
{
    [Theory]
    [InlineData("a:b", "a b")]                 // column filter colon → token split
    [InlineData("NEAR(", "\"NEAR\"")]           // operator keyword → quoted phrase (never a syntax error)
    [InlineData("\"x\"", "x")]                 // phrase quotes → bare word
    [InlineData("and", "\"and\"")]             // operator keyword colliding with a word → quoted
    [InlineData("NOT OR", "\"NOT\" \"OR\"")]   // ditto, multi-word (bare 'NOT OR' is a MATCH syntax error)
    [InlineData("", null)]                     // empty → null (caller answers empty set)
    [InlineData("   ", null)]                  // whitespace only → null
    [InlineData("...!!!@#$%", null)]           // no word characters → null
    [InlineData("hello_world", "hello_world")] // underscore is a word character
    [InlineData("  spaces   everywhere  ", "spaces everywhere")]
    [InlineData("emoji 🙂 test", "emoji test")]
    public void SanitizeFtsQuery_ProducesSafeTokenList(string? query, string? expected) =>
        Assert.Equal(expected, ApiEndpoints.SanitizeFtsQuery(query));
}
