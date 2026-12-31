using Eva.Web.Services;

namespace Eva.Tests;

public sealed class ChatWebFetchUrlTests
{
    [Theory]
    [InlineData("Open https://example.com/a)", "https://example.com/a)")]
    [InlineData("Read [the page](https://example.com/a(b))", "https://example.com/a(b)")]
    [InlineData("Compare https://example.com/,https://example.org/", null)]
    [InlineData("Compare https://example.com/ and https://example.org/", null)]
    public void FromMessagePreservesExactUnambiguousDestination(string message, string? expected) =>
        Assert.Equal(expected, ChatWebFetchUrl.FromMessage(message));
}
